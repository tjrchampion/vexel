using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace XStream.Core.Pc;

/// <summary>
/// Just enough of the ENet protocol (reliable UDP, as GameStream hosts use for the control stream on port 47999) for
/// one connection: connect / verify, reliable in-order messages per channel with acknowledgements and resends,
/// unreliable and unsequenced messages, reliable fragments in, pings and disconnect. Everything is big-endian.
///
/// Datagram: u16 peer id (bit 15: a sent time follows, bits 12-13: session id, low 12 bits: peer id, 0xFFF = none
/// yet) | [u16 sent time] | commands. Each command: u8 command (low nibble: type, 0x80: acknowledge me,
/// 0x40: unsequenced) | u8 channel | u16 reliable sequence number | type-specific fields | data.
///
/// The same class is both ends: the client (<see cref="EnetClient"/>) and the fake host's server side
/// (<see cref="EnetServer"/>) differ only in who sends CONNECT. Data goes out through <see cref="Send"/>;
/// datagrams come in through <see cref="Process"/>; <see cref="Service"/> (every few ms) resends and pings.
/// </summary>
public sealed class EnetConnection
{
    public const byte CmdAck = 1, CmdConnect = 2, CmdVerifyConnect = 3, CmdDisconnect = 4, CmdPing = 5,
        CmdReliable = 6, CmdUnreliable = 7, CmdFragment = 8, CmdUnsequenced = 9, CmdBandwidthLimit = 10,
        CmdThrottleConfigure = 11, CmdUnreliableFragment = 12;
    public const byte FlagAck = 0x80, FlagUnsequenced = 0x40;
    public const ushort HeaderSentTime = 0x8000, HeaderCompressed = 0x4000, NoPeer = 0x0FFF;
    public const byte SystemChannel = 0xFF;
    private static readonly int[] Sizes = [0, 8, 48, 44, 8, 4, 6, 8, 24, 8, 12, 16, 24];
    public static int CommandSize(int type) => type is > 0 and < 13 ? Sizes[type] : 0;

    private readonly Action<byte[]> _send;
    private readonly object _gate = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    // Who we are to the other end, from CONNECT / VERIFY_CONNECT.
    public ushort OutgoingPeerId { get; set; } = NoPeer;
    public byte OutgoingSessionId { get; set; }
    public byte IncomingSessionId { get; set; }
    public ushort IncomingPeerId { get; set; }
    public uint ConnectId { get; set; }
    public int ChannelCount { get; set; } = 1;
    public bool Connected { get; private set; }
    public bool Closed { get; private set; }

    private readonly ushort[] _outReliable = new ushort[256];
    private readonly ushort[] _outUnreliable = new ushort[256];
    private ushort _unsequencedGroup;
    private readonly ushort[] _inReliable = new ushort[256];           // last reliable seq delivered, per channel
    private readonly Dictionary<ushort, Incoming>[] _early = new Dictionary<ushort, Incoming>[256]; // arrived ahead of order
    private readonly Dictionary<(byte, ushort), Fragments> _fragments = [];
    private readonly List<Outgoing> _unacked = [];
    private readonly List<(byte Channel, ushort Seq, ushort SentTime)> _acks = [];
    private double _lastSendMs, _lastReceiveMs;

    private sealed class Outgoing
    {
        public byte Channel; public ushort Seq; public required byte[] Command;
        public double FirstSentMs, LastSentMs, RtoMs;
    }
    private readonly record struct Incoming(byte Type, byte[] Data, ushort StartSeq, uint Count, uint Number, uint Total, uint Offset);
    private sealed class Fragments { public required byte[] Data; public uint Left; public bool[] Have = []; }

    /// <summary>A message arrived (channel, bytes), in order for reliable ones. Called on the thread that runs <see cref="Process"/>.</summary>
    public event Action<byte, byte[]>? Received;
    /// <summary>The other end disconnected, or stopped answering (true: timed out).</summary>
    public event Action<bool>? Disconnected;
    /// <summary>VERIFY_CONNECT arrived (client side) or CONNECT was accepted (server side).</summary>
    public event Action? Established;

    public double RttMs { get; private set; } = 50;
    /// <summary>Give up when something reliable goes unacknowledged this long.</summary>
    public double TimeoutMs { get; set; } = 10_000;
    public long Resent { get; private set; }

    public EnetConnection(Action<byte[]> send) => _send = send;

    private double NowMs => _clock.Elapsed.TotalMilliseconds;
    private ushort SentTime => (ushort)((long)NowMs & 0xFFFF);

    // ---- Sending -----------------------------------------------------------------------------------------

    private void Transmit(params byte[][] commands)
    {
        int len = 4 + commands.Sum(c => c.Length);
        var p = new byte[len];
        ushort peer = OutgoingPeerId;
        if (peer != NoPeer) peer |= (ushort)(OutgoingSessionId << 12);
        BinaryPrimitives.WriteUInt16BigEndian(p, (ushort)(peer | HeaderSentTime));
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), SentTime);
        int o = 4;
        foreach (var c in commands) { c.CopyTo(p, o); o += c.Length; }
        _lastSendMs = NowMs;
        try { _send(p); } catch (SocketException) { } catch (ObjectDisposedException) { }
    }

    private static byte[] Command(byte type, byte channel, ushort seq, int size, int dataLength = 0)
    {
        var c = new byte[size + dataLength];
        c[0] = type; c[1] = channel;
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(2), seq);
        return c;
    }

    /// <summary>Queue a reliable command (already carrying its sequence number) and send it now.</summary>
    private void SendTracked(byte channel, ushort seq, byte[] cmd)
    {
        lock (_gate)
            _unacked.Add(new Outgoing { Channel = channel, Seq = seq, Command = cmd, FirstSentMs = NowMs, LastSentMs = NowMs, RtoMs = Math.Max(100, RttMs * 2 + 20) });
        Transmit(cmd);
    }

    private ushort NextReliable(byte channel) { lock (_gate) return ++_outReliable[channel]; }

    /// <summary>Client side: CONNECT with the session's connect data (GameStream: X-SS-Connect-Data from RTSP).</summary>
    public void SendConnect(uint connectData, int channels, uint mtu = 1400)
    {
        ConnectId = (uint)Random.Shared.Next();
        ushort seq = NextReliable(SystemChannel);
        var c = Command(CmdConnect | FlagAck, SystemChannel, seq, 48);
        var s = c.AsSpan(4);
        BinaryPrimitives.WriteUInt16BigEndian(s, IncomingPeerId);
        s[2] = 0xFF; s[3] = 0xFF;                                         // session ids: the host picks
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], mtu);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], 32768);             // window size
        BinaryPrimitives.WriteUInt32BigEndian(s[12..], (uint)channels);
        BinaryPrimitives.WriteUInt32BigEndian(s[16..], 0);                // incoming bandwidth: unlimited
        BinaryPrimitives.WriteUInt32BigEndian(s[20..], 0);                // outgoing bandwidth
        BinaryPrimitives.WriteUInt32BigEndian(s[24..], 5000);             // packet throttle interval
        BinaryPrimitives.WriteUInt32BigEndian(s[28..], 2);                // throttle acceleration
        BinaryPrimitives.WriteUInt32BigEndian(s[32..], 2);                // throttle deceleration
        BinaryPrimitives.WriteUInt32BigEndian(s[36..], ConnectId);
        BinaryPrimitives.WriteUInt32BigEndian(s[40..], connectData);
        ChannelCount = channels;
        SendTracked(SystemChannel, seq, c);
    }

    public void SendReliable(byte channel, ReadOnlySpan<byte> data)
    {
        if (Closed) return;
        if (data.Length > 1200) throw new ArgumentException("Message too big for one ENet packet");
        ushort seq = NextReliable(channel);
        var c = Command(CmdReliable | FlagAck, channel, seq, 6, data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(4), (ushort)data.Length);
        data.CopyTo(c.AsSpan(6));
        SendTracked(channel, seq, c);
    }

    public void SendUnreliable(byte channel, ReadOnlySpan<byte> data)
    {
        if (Closed) return;
        ushort rel, unrel;
        lock (_gate) { rel = _outReliable[channel]; unrel = ++_outUnreliable[channel]; }
        var c = Command(CmdUnreliable, channel, rel, 8, data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(4), unrel);
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(6), (ushort)data.Length);
        data.CopyTo(c.AsSpan(8));
        Transmit(c);
    }

    public void SendUnsequenced(byte channel, ReadOnlySpan<byte> data)
    {
        if (Closed) return;
        ushort group;
        lock (_gate) group = ++_unsequencedGroup;
        var c = Command(CmdUnsequenced | FlagUnsequenced, channel, 0, 8, data.Length);
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(4), group);
        BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(6), (ushort)data.Length);
        data.CopyTo(c.AsSpan(8));
        Transmit(c);
    }

    /// <summary>Say goodbye (best effort: sent twice, not waited for).</summary>
    public void Disconnect()
    {
        if (Closed) return;
        if (Connected)
        {
            var c = Command(CmdDisconnect, SystemChannel, 0, 8);
            Transmit(c);
            Transmit(c);
        }
        Closed = true;
        Connected = false;
    }

    /// <summary>Resend what's unacknowledged, ping when idle, send pending acks. Call every 10-20 ms.</summary>
    public void Service()
    {
        if (Closed) return;
        double now = NowMs;
        List<byte[]> resend = [];
        bool timedOut = false;
        lock (_gate)
        {
            foreach (var o in _unacked)
            {
                if (now - o.FirstSentMs > TimeoutMs) { timedOut = true; break; }
                if (now - o.LastSentMs < o.RtoMs) continue;
                o.LastSentMs = now;
                o.RtoMs = Math.Min(o.RtoMs * 2, 2000);
                resend.Add(o.Command);
                Resent++;
            }
        }
        if (timedOut)
        {
            Closed = true; Connected = false;
            Disconnected?.Invoke(true);
            return;
        }
        foreach (var c in resend) Transmit(c);
        // Keep the connection alive (and the RTT measured) when nothing else is going.
        if (Connected && now - _lastSendMs > 500)
        {
            ushort seq = NextReliable(SystemChannel);
            SendTracked(SystemChannel, seq, Command(CmdPing | FlagAck, SystemChannel, seq, 4));
        }
    }

    public double SinceReceiveMs => NowMs - _lastReceiveMs;

    // ---- Receiving ---------------------------------------------------------------------------------------

    /// <summary>One datagram from the other end.</summary>
    public void Process(ReadOnlySpan<byte> p)
    {
        if (p.Length < 2 || Closed) return;
        ushort h = BinaryPrimitives.ReadUInt16BigEndian(p);
        if ((h & HeaderCompressed) != 0) return; // never negotiated
        int o = 2;
        ushort sentTime = 0;
        if ((h & HeaderSentTime) != 0)
        {
            if (p.Length < 4) return;
            sentTime = BinaryPrimitives.ReadUInt16BigEndian(p[2..]);
            o = 4;
        }
        _lastReceiveMs = NowMs;
        var deliver = new List<(byte, byte[])>();
        bool established = false, disconnected = false;
        while (o + 4 <= p.Length)
        {
            byte raw = p[o];
            int type = raw & 0x0F;
            int size = CommandSize(type);
            if (size == 0 || o + size > p.Length) break;
            byte channel = p[o + 1];
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(p[(o + 2)..]);
            var body = p[(o + 4)..];
            int dataLen = 0;
            switch (type)
            {
                case CmdReliable: dataLen = BinaryPrimitives.ReadUInt16BigEndian(body); break;
                case CmdUnreliable or CmdUnsequenced: dataLen = BinaryPrimitives.ReadUInt16BigEndian(body[2..]); break;
                case CmdFragment or CmdUnreliableFragment: dataLen = BinaryPrimitives.ReadUInt16BigEndian(body[2..]); break;
            }
            if (o + size + dataLen > p.Length) break;
            var data = p.Slice(o + size, dataLen).ToArray();
            if ((raw & FlagAck) != 0) lock (_gate) _acks.Add((channel, seq, sentTime));

            switch (type)
            {
                case CmdAck:
                {
                    ushort acked = BinaryPrimitives.ReadUInt16BigEndian(body);
                    ushort ackTime = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
                    lock (_gate)
                    {
                        int i = _unacked.FindIndex(u => u.Channel == channel && u.Seq == acked);
                        if (i >= 0) _unacked.RemoveAt(i);
                    }
                    double rtt = (ushort)(SentTime - ackTime);
                    if (rtt < 10_000) RttMs = RttMs * 0.875 + rtt * 0.125;
                    break;
                }
                case CmdConnect: // server side
                {
                    if (Connected) break; // a resend: the acknowledgement above is enough
                    IncomingPeerId = 0;
                    OutgoingPeerId = BinaryPrimitives.ReadUInt16BigEndian(body);
                    // Session ids: the next free ones after what the client offered (0xFF: anything).
                    OutgoingSessionId = (byte)((body[2] == 0xFF ? 0 : body[2] + 1) & 3);
                    IncomingSessionId = (byte)((body[3] == 0xFF ? 0 : body[3] + 1) & 3);
                    ChannelCount = (int)Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(body[12..]), 1, 255);
                    ConnectId = BinaryPrimitives.ReadUInt32BigEndian(body[36..]);
                    ConnectData = BinaryPrimitives.ReadUInt32BigEndian(body[40..]);
                    ushort vseq = NextReliable(SystemChannel);
                    var v = Command(CmdVerifyConnect | FlagAck, SystemChannel, vseq, 44);
                    var s = v.AsSpan(4);
                    BinaryPrimitives.WriteUInt16BigEndian(s, IncomingPeerId);
                    s[2] = OutgoingSessionId; s[3] = IncomingSessionId;
                    body[4..36].CopyTo(s[4..36]); // mtu, window, channels, bandwidths, throttle: as asked
                    BinaryPrimitives.WriteUInt32BigEndian(s[12..], (uint)ChannelCount);
                    BinaryPrimitives.WriteUInt32BigEndian(s[36..], ConnectId);
                    Connected = true;
                    established = true;
                    lock (_gate) _unacked.Add(new Outgoing { Channel = SystemChannel, Seq = vseq, Command = v, FirstSentMs = NowMs, LastSentMs = NowMs, RtoMs = 200 });
                    _pendingVerify = v;
                    break;
                }
                case CmdVerifyConnect: // client side
                {
                    OutgoingPeerId = (ushort)(BinaryPrimitives.ReadUInt16BigEndian(body) & 0x0FFF);
                    IncomingSessionId = body[2];
                    OutgoingSessionId = body[3];
                    ChannelCount = (int)Math.Clamp(BinaryPrimitives.ReadUInt32BigEndian(body[12..]), 1, 255);
                    lock (_gate) _unacked.RemoveAll(u => u.Channel == SystemChannel && u.Command[0] == (CmdConnect | FlagAck));
                    if (!Connected) { Connected = true; established = true; }
                    break;
                }
                case CmdDisconnect:
                    disconnected = true;
                    break;
                case CmdReliable or CmdFragment:
                {
                    var item = type == CmdReliable
                        ? new Incoming(CmdReliable, data, 0, 0, 0, 0, 0)
                        : new Incoming(CmdFragment, data, BinaryPrimitives.ReadUInt16BigEndian(body), BinaryPrimitives.ReadUInt32BigEndian(body[4..]),
                            BinaryPrimitives.ReadUInt32BigEndian(body[8..]), BinaryPrimitives.ReadUInt32BigEndian(body[12..]), BinaryPrimitives.ReadUInt32BigEndian(body[16..]));
                    lock (_gate)
                    {
                        short ahead = (short)(seq - _inReliable[channel]);
                        if (ahead <= 0) break; // a resend of something already delivered (acked again above)
                        (_early[channel] ??= [])[seq] = item;
                        // Deliver everything now in order.
                        while (_early[channel].Remove((ushort)(_inReliable[channel] + 1), out var next))
                        {
                            _inReliable[channel]++;
                            if (next.Type == CmdReliable) deliver.Add((channel, next.Data));
                            else if (Assemble(channel, next) is { } whole) deliver.Add((channel, whole));
                        }
                    }
                    break;
                }
                case CmdUnreliable or CmdUnsequenced:
                    deliver.Add((channel, data));
                    break;
                // Ping, bandwidth limit, throttle configure: nothing to do beyond the acknowledgement.
            }
            o += size + dataLen;
        }
        FlushAcks();
        if (_pendingVerify is { } pv) { _pendingVerify = null; Transmit(pv); }
        if (established) Established?.Invoke();
        foreach (var (ch, d) in deliver) Received?.Invoke(ch, d);
        if (disconnected && !Closed)
        {
            Closed = true; Connected = false;
            Disconnected?.Invoke(false);
        }
    }

    private byte[]? _pendingVerify;
    /// <summary>Server side: the client's connect data (GameStream uses it to match the control stream to the session).</summary>
    public uint ConnectData { get; private set; }

    private byte[]? Assemble(byte channel, Incoming f)
    {
        if (f.Total > 1 << 20 || f.Count == 0 || f.Count > 4096 || f.Number >= f.Count || f.Offset + f.Data.Length > f.Total) return null;
        var key = (channel, f.StartSeq);
        if (!_fragments.TryGetValue(key, out var fr))
            _fragments[key] = fr = new Fragments { Data = new byte[f.Total], Left = f.Count, Have = new bool[f.Count] };
        if (fr.Have[f.Number]) return null;
        fr.Have[f.Number] = true;
        f.Data.CopyTo(fr.Data, (int)f.Offset);
        if (--fr.Left > 0) return null;
        _fragments.Remove(key);
        return fr.Data;
    }

    private void FlushAcks()
    {
        List<byte[]> cmds;
        lock (_gate)
        {
            if (_acks.Count == 0) return;
            cmds = _acks.Select(a =>
            {
                var c = Command(CmdAck, a.Channel, a.Seq, 8);
                BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(4), a.Seq);
                BinaryPrimitives.WriteUInt16BigEndian(c.AsSpan(6), a.SentTime);
                return c;
            }).ToList();
            _acks.Clear();
        }
        // A handful per datagram keeps them well under the MTU.
        foreach (var chunk in cmds.Chunk(32)) Transmit(chunk);
    }
}

/// <summary>The client end of an ENet connection over its own UDP socket, serviced on a background thread.</summary>
public sealed class EnetClient : IDisposable
{
    private readonly Socket _socket;
    private readonly EnetConnection _conn;
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly ManualResetEventSlim _up = new();

    public EnetConnection Connection => _conn;
    public event Action<byte, byte[]>? Received { add => _conn.Received += value; remove => _conn.Received -= value; }
    public event Action<bool>? Disconnected { add => _conn.Disconnected += value; remove => _conn.Disconnected -= value; }

    public EnetClient(IPEndPoint host)
    {
        _socket = new Socket(host.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _socket.Connect(host);
        _conn = new EnetConnection(p => _socket.Send(p));
        _conn.Established += _up.Set;
        _thread = new Thread(Loop) { IsBackground = true, Name = "vexel-pc-enet" };
    }

    /// <summary>Connect, waiting up to <paramref name="timeout"/> for the host to accept.</summary>
    public void Connect(uint connectData, int channels, TimeSpan timeout)
    {
        _thread.Start();
        _conn.SendConnect(connectData, channels);
        if (!_up.Wait(timeout)) throw new TimeoutException("The PC's control stream didn't answer");
    }

    private void Loop()
    {
        var buf = new byte[2048];
        _socket.ReceiveTimeout = 10;
        while (!_stop)
        {
            try
            {
                if (_socket.Poll(10_000, SelectMode.SelectRead))
                {
                    int n = _socket.Receive(buf);
                    _conn.Process(buf.AsSpan(0, n));
                }
            }
            catch (SocketException) { /* ICMP unreachable while the host starts up: keep trying */ }
            catch (ObjectDisposedException) { return; }
            _conn.Service();
        }
    }

    public void Dispose()
    {
        try { _conn.Disconnect(); } catch { }
        _stop = true;
        if (_thread.IsAlive) _thread.Join(500);
        _socket.Dispose();
    }
}

/// <summary>The host end for one client (the fake host): accepts the first CONNECT and talks only to that address.</summary>
public sealed class EnetServer : IDisposable
{
    private readonly Socket _socket;
    private EnetConnection? _conn;
    private EndPoint? _peer;
    private readonly Thread _thread;
    private volatile bool _stop;

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;
    public EnetConnection? Connection => _conn;
    public event Action<EnetConnection>? Accepted;
    public event Action<byte, byte[]>? Received;
    public event Action<bool>? Disconnected;

    public EnetServer(IPAddress bind, int port)
    {
        _socket = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(new IPEndPoint(bind, port));
        _thread = new Thread(Loop) { IsBackground = true, Name = "vexel-fake-enet" };
        _thread.Start();
    }

    private void Loop()
    {
        var buf = new byte[2048];
        while (!_stop)
        {
            try
            {
                if (_socket.Poll(10_000, SelectMode.SelectRead))
                {
                    EndPoint from = new IPEndPoint(_socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                    int n = _socket.ReceiveFrom(buf, ref from);
                    // A new connection only starts with CONNECT (a late goodbye from the last one is ignored).
                    bool connect = n >= 5 && (buf[4] & 0x0F) == EnetConnection.CmdConnect;
                    if ((_conn is null || _conn.Closed) && !connect) continue;
                    if (_conn is null || _conn.Closed)
                    {
                        _peer = from;
                        var c = new EnetConnection(p => _socket.SendTo(p, _peer!));
                        c.Received += (ch, d) => Received?.Invoke(ch, d);
                        c.Disconnected += t => Disconnected?.Invoke(t);
                        c.Established += () => Accepted?.Invoke(c);
                        _conn = c;
                    }
                    if (from.Equals(_peer)) _conn.Process(buf.AsSpan(0, n));
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return; }
            _conn?.Service();
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { _conn?.Disconnect(); } catch { }
        if (_thread.IsAlive) _thread.Join(500);
        _socket.Dispose();
    }
}
