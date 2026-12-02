using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using XStream.Core.Together;

namespace XStream.Core.Party;

/// <summary>Someone in a voice party. Slot 0 carries it (everyone else connects to them).</summary>
public sealed record VoiceMember(int Slot, string Name, bool Muted);

/// <param name="Loopback">Also offer 127.0.0.1 (testing).</param>
public sealed record VoiceLinkOptions(string Name, bool Stun = true, bool PortMapping = true, bool Loopback = false);

public enum VoiceEnd { Left, HostLeft, Removed, Full, WrongVersion, Unreachable, Lost }

/// <summary>What the two ends of a voice party share: the UDP socket, finding its addresses, and messages that must arrive.
/// Packets are sealed by <see cref="TogetherCipher"/>, with a key that's only in the invite.</summary>
public abstract class VoiceLink : IDisposable
{
    public const byte Version = 1;
    public const int MaxMembers = 8, MaxVoice = 400, MaxText = 1000;
    internal enum Msg : byte { Hello = 0x40, Welcome, Roster, Ping, Pong, Voice, Text, Ack, Bye, Punch, State }

    /// <summary>The messages that are sent until they're acknowledged, for one connection.</summary>
    internal sealed class Reliable
    {
        private readonly Dictionary<uint, (byte[] body, double next)> _out = [];
        private readonly Queue<uint> _order = new();
        private readonly HashSet<uint> _got = [];
        private uint _next;
        public byte[] Add(string text, double now)
        {
            var t = Encoding.UTF8.GetBytes(text);
            var b = new byte[5 + t.Length];
            b[0] = (byte)Msg.Text;
            lock (_out)
            {
                uint id = ++_next;
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), id);
                t.CopyTo(b, 5);
                if (_out.Count < 64) _out[id] = (b, now + 250);
            }
            return b;
        }
        public List<byte[]> Due(double now)
        {
            lock (_out)
            {
                var due = new List<byte[]>();
                foreach (var (id, m) in _out.ToList()) if (now >= m.next) { due.Add(m.body); _out[id] = (m.body, now + 250); }
                return due;
            }
        }
        public void Acked(uint id) { lock (_out) _out.Remove(id); }
        /// <summary>False: it had come already.</summary>
        public bool First(uint id)
        {
            if (!_got.Add(id)) return false;
            _order.Enqueue(id);
            if (_order.Count > 512) _got.Remove(_order.Dequeue());
            return true;
        }
    }

    protected readonly Socket Udp;
    protected readonly VoiceLinkOptions Options;
    protected volatile bool Running;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Dictionary<string, TaskCompletionSource<IPEndPoint>> _stun = [];
    private readonly List<NatTraversal.PortMapping> _mappings = [];
    private readonly byte[] _sealBuf = new byte[2048];
    private Thread? _recv;
    private Timer? _timer;
    private int _ticking;

    public event Action<string>? Log;
    /// <summary>Someone's voice: their slot, sequence number, Opus. Network thread.</summary>
    public event Action<int, ushort, byte[]>? Voice;
    /// <summary><see cref="Members"/> changed: read it then (two changes at once can't arrive in the wrong order).</summary>
    public event Action? MembersChanged;
    /// <summary>A message between the two ends (slot, text). Network thread.</summary>
    public event Action<int, string>? Text;

    protected VoiceLink(VoiceLinkOptions options)
    {
        Options = options;
        Udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 1 << 19 };
        TogetherHost.IgnoreConnReset(Udp);
        Udp.Bind(new IPEndPoint(IPAddress.Any, 0));
    }

    public IReadOnlyList<VoiceMember> Members { get; private set; } = [];
    public double NowMs => _clock.Elapsed.TotalMilliseconds;

    protected void Run()
    {
        Running = true;
        _recv = new Thread(Receive) { IsBackground = true, Name = "vexel-party-voice", Priority = ThreadPriority.AboveNormal };
        _recv.Start();
        _timer = new Timer(_ =>
        {
            if (!Running || Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try { Tick(NowMs); } catch (Exception e) { Say(e.Message); } finally { Volatile.Write(ref _ticking, 0); }
        }, null, 100, 100);
    }

    public abstract void SendVoice(ReadOnlySpan<byte> opus, ushort seq);
    public abstract void SetMuted(bool muted);
    protected abstract void Handle(ReadOnlySpan<byte> packet, byte[] body, IPEndPoint from);
    protected abstract void Tick(double now);

    protected void Say(string text) => Log?.Invoke("Party voice: " + text);
    protected void OnVoice(int slot, ushort seq, ReadOnlySpan<byte> opus) => Voice?.Invoke(slot, seq, opus.ToArray());
    protected void OnText(int slot, string text) => Text?.Invoke(slot, text);
    protected bool StoreMembers(IReadOnlyList<VoiceMember> m)
    {
        if (m.SequenceEqual(Members)) return false;
        Members = m;
        return true;
    }
    protected void MembersAreChanged() => MembersChanged?.Invoke();

    protected void Send(TogetherCipher cipher, ReadOnlySpan<byte> body, IPEndPoint to)
    {
        lock (_sealBuf)
        {
            try { int n = cipher.Seal(body, _sealBuf); Udp.SendTo(_sealBuf, 0, n, SocketFlags.None, to); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }
    }

    internal static byte[] Simple(Msg m, params byte[] rest) => [(byte)m, .. rest];

    private void Receive()
    {
        var buf = new byte[2048];
        var body = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (Running)
        {
            int n;
            // Poll first: closing a socket doesn't reliably wake a blocked receive (macOS).
            try { if (!Udp.Poll(20_000, SelectMode.SelectRead)) continue; n = Udp.ReceiveFrom(buf, ref from); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            var pkt = buf.AsSpan(0, n);
            try
            {
                if (NatTraversal.IsStun(pkt))
                {
                    if (!NatTraversal.TryParseStunResponse(pkt, out var tx, out var mapped) || mapped is null) continue;
                    TaskCompletionSource<IPEndPoint>? w;
                    lock (_stun) _stun.Remove(Convert.ToHexString(tx), out w);
                    w?.TrySetResult(mapped);
                }
                else Handle(pkt, body, new IPEndPoint(((IPEndPoint)from).Address, ((IPEndPoint)from).Port));
            }
            catch (Exception e) { Say("bad packet: " + e.Message); }
        }
    }

    /// <summary>Addresses the other end might reach us at (a second or two).</summary>
    protected async Task<List<Candidate>> GatherAsync(bool mapping)
    {
        int port = ((IPEndPoint)Udp.LocalEndPoint!).Port;
        var wait = TimeSpan.FromSeconds(2.5);
        var found = new List<Task<Candidate?>>();
        if (Options.Stun) found.Add(StunAsync());
        if (mapping && Options.PortMapping)
        {
            found.Add(MapAsync(NatTraversal.UpnpMapAsync(port, wait, Say), CandidateKind.Upnp));
            found.Add(MapAsync(NatTraversal.NatPmpMapAsync(port, wait, Say), CandidateKind.NatPmp));
        }
        try { await Task.WhenAll(found).WaitAsync(wait + TimeSpan.FromSeconds(1)); } catch { }
        var list = new List<Candidate>();
        foreach (var t in found) if (t.IsCompletedSuccessfully && t.Result is { } c && !list.Any(x => x.EndPoint.Equals(c.EndPoint))) list.Add(c);
        foreach (var a in NatTraversal.LanAddresses().Take(3)) list.Add(new Candidate(CandidateKind.Lan, new IPEndPoint(a, port)));
        if (Options.Loopback || list.Count == 0) list.Add(new Candidate(CandidateKind.Loopback, new IPEndPoint(IPAddress.Loopback, port)));
        return list.Take(TogetherCode.MaxCandidates).ToList();
    }

    private async Task<Candidate?> MapAsync(Task<NatTraversal.PortMapping?> mapping, CandidateKind kind)
    {
        if (await mapping is not { } m) return null;
        lock (_mappings) _mappings.Add(m);
        if (!Running) { await m.RemoveAsync(); return null; }
        return new Candidate(kind, m.External);
    }

    private async Task<Candidate?> StunAsync()
    {
        var answers = new List<Task<IPEndPoint>>();
        foreach (var (host, port) in NatTraversal.StunServers)
        {
            try
            {
                var ip = (await Dns.GetHostAddressesAsync(host).WaitAsync(TimeSpan.FromSeconds(1))).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ip is null) continue;
                var req = NatTraversal.StunRequest(out var tx);
                var tcs = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_stun) _stun[Convert.ToHexString(tx)] = tcs;
                for (int i = 0; i < 3; i++) Udp.SendTo(req, new IPEndPoint(ip, port));
                answers.Add(tcs.Task);
            }
            catch { /* this server isn't reachable */ }
        }
        if (answers.Count == 0) return null;
        try { return new Candidate(CandidateKind.Stun, await await Task.WhenAny(answers).WaitAsync(TimeSpan.FromSeconds(1.5))); }
        catch (TimeoutException) { return null; }
    }

    protected static string CleanName(string s) => PartyClient.Clean(s, 24) is { Length: > 0 } n ? n : "Friend";

    public virtual void Dispose()
    {
        Running = false;
        _timer?.Dispose();
        if (_recv is { } t && t != Thread.CurrentThread) t.Join(300);
        try { Udp.Close(); } catch { }
        List<NatTraversal.PortMapping> maps;
        lock (_mappings) { maps = [.. _mappings]; _mappings.Clear(); }
        foreach (var m in maps) _ = Task.Run(async () => { try { await m.RemoveAsync(); } catch { } });
    }
}

/// <summary>The member everyone connects to: passes each person's voice on to the others, unchanged.</summary>
public sealed class VoiceHost(VoiceLinkOptions options) : VoiceLink(options)
{
    private sealed class Guest
    {
        public required ulong Id;
        public required TogetherCipher Cipher;
        public required IPEndPoint EndPoint;
        public required string Name;
        public required int Slot;
        public bool Muted;
        public double HeardMs, WindowMs;
        public int InWindow;
        public readonly Reliable Texts = new();
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<ulong, Guest> _guests = [];
    private readonly Dictionary<ulong, (TogetherCipher Cipher, IReadOnlyList<Candidate> To, double Until)> _punch = [];
    private TogetherInvite? _invite;
    private bool _muted;
    private int _tick;

    /// <summary>The code that lets someone in (again after someone's removed: the old one no longer works).</summary>
    public event Action<string>? InviteReady;
    public event Action<VoiceMember, bool>? Left;
    public string? Invite { get; private set; }

    public void Start()
    {
        Run();
        Roster();
        _ = Task.Run(async () =>
        {
            try
            {
                var c = await GatherAsync(mapping: true);
                if (Running) SetInvite(TogetherInvite.New(c));
            }
            catch (Exception e) { Say(e.Message); }
        });
    }

    private void SetInvite(TogetherInvite i)
    {
        lock (_lock) _invite = i;
        Invite = i.Encode();
        InviteReady?.Invoke(Invite);
    }

    /// <summary>Someone invited is trying to reach us: send to them too, so both routers open.</summary>
    public bool AcceptReply(string code)
    {
        if (TogetherReply.TryParse(code, out _) is not { } r) return false;
        lock (_lock)
        {
            if (_invite is not { } inv || _guests.ContainsKey(r.ConnectionId) || _punch.Count >= 16 && !_punch.ContainsKey(r.ConnectionId)) return false;
            if (_punch.Remove(r.ConnectionId, out var old)) old.Cipher.Dispose();
            _punch[r.ConnectionId] = (new TogetherCipher(inv.Key, inv.SessionId, r.ConnectionId, isHost: true), r.Candidates.Take(TogetherCode.MaxCandidates).ToList(), NowMs + 20_000);
        }
        return true;
    }

    protected override void Handle(ReadOnlySpan<byte> packet, byte[] body, IPEndPoint from)
    {
        if (!TogetherCipher.TryPeek(packet, out ulong id, out bool fromHost) || fromHost) return;
        Guest? g;
        lock (_lock) _guests.TryGetValue(id, out g);
        if (g is null) { Knock(id, packet, body, from); return; }
        if (!g.Cipher.Open(packet, body, out int n) || n == 0) return;
        double now = NowMs;
        g.HeardMs = now;
        g.EndPoint = from;
        var b = body.AsSpan(0, n);
        switch ((Msg)b[0])
        {
            case Msg.Hello: Welcome(g); break;
            case Msg.Ping when n == 5: b[0] = (byte)Msg.Pong; Send(g.Cipher, b, from); break;
            case Msg.State when n == 2: if (g.Muted != (b[1] != 0)) { g.Muted = b[1] != 0; Roster(); } break;
            case Msg.Voice when n > 4 && n <= 4 + MaxVoice:
                if (now - g.WindowMs >= 1000) { g.WindowMs = now; g.InWindow = 0; }
                if (++g.InWindow > TogetherHost.MaxVoicePerSecond) break;
                b[1] = (byte)g.Slot;
                foreach (var o in Others(g)) Send(o.Cipher, b, o.EndPoint);
                OnVoice(g.Slot, BinaryPrimitives.ReadUInt16BigEndian(b[2..]), b[4..]);
                break;
            case Msg.Text when n > 5 && n <= 5 + MaxText:
                Send(g.Cipher, Ack(b), from);
                if (g.Texts.First(BinaryPrimitives.ReadUInt32BigEndian(b[1..]))) OnText(g.Slot, Encoding.UTF8.GetString(b[5..]));
                break;
            case Msg.Ack when n == 5: g.Texts.Acked(BinaryPrimitives.ReadUInt32BigEndian(b[1..])); break;
            case Msg.Bye: Remove(g, removed: false); break;
        }
    }

    internal static byte[] Ack(ReadOnlySpan<byte> text) => [(byte)Msg.Ack, .. text.Slice(1, 4)];

    /// <summary>Only a hello sealed with the invite's key is let in.</summary>
    private void Knock(ulong id, ReadOnlySpan<byte> packet, byte[] body, IPEndPoint from)
    {
        TogetherInvite? inv;
        lock (_lock) inv = _invite;
        if (inv is null) return;
        var cipher = new TogetherCipher(inv.Key, inv.SessionId, id, isHost: true);
        if (!cipher.Open(packet, body, out int n) || n < 2 || (Msg)body[0] != Msg.Hello) { cipher.Dispose(); return; }
        if (body[1] != Version) { Send(cipher, Simple(Msg.Bye, (byte)VoiceEnd.WrongVersion), from); cipher.Dispose(); return; }
        Guest g;
        lock (_lock)
        {
            int slot = Enumerable.Range(1, MaxMembers - 1).FirstOrDefault(s => _guests.Values.All(x => x.Slot != s));
            if (slot == 0) { Send(cipher, Simple(Msg.Bye, (byte)VoiceEnd.Full), from); cipher.Dispose(); return; }
            g = new Guest { Id = id, Cipher = cipher, EndPoint = from, Name = CleanName(Encoding.UTF8.GetString(body.AsSpan(2, Math.Min(n - 2, 96)))), Slot = slot, HeardMs = NowMs };
            _guests[id] = g;
            if (_punch.Remove(id, out var p)) p.Cipher.Dispose();
        }
        Welcome(g);
        Roster();
    }

    private void Welcome(Guest g) { Send(g.Cipher, Simple(Msg.Welcome, (byte)g.Slot), g.EndPoint); Send(g.Cipher, RosterBody(Members), g.EndPoint); }

    private Guest[] All() { lock (_lock) return [.. _guests.Values.OrderBy(g => g.Slot)]; }
    private Guest[] Others(Guest g) { lock (_lock) return [.. _guests.Values.Where(x => x != g)]; }

    private void Roster()
    {
        Guest[] all;
        List<VoiceMember> m;
        bool changed;
        lock (_lock)
        {
            all = [.. _guests.Values.OrderBy(g => g.Slot)];
            m = [new(0, CleanName(Options.Name), _muted), .. all.Select(g => new VoiceMember(g.Slot, g.Name, g.Muted))];
            changed = StoreMembers(m);
        }
        var body = RosterBody(m);
        foreach (var g in all) Send(g.Cipher, body, g.EndPoint);
        if (changed) MembersAreChanged();
    }

    private static byte[] RosterBody(IReadOnlyList<VoiceMember> members)
    {
        var b = new List<byte> { (byte)Msg.Roster };
        foreach (var m in members)
        {
            var name = Encoding.UTF8.GetBytes(m.Name);
            b.AddRange([(byte)m.Slot, (byte)(m.Muted ? 1 : 0), (byte)name.Length, .. name]);
        }
        return [.. b];
    }

    public override void SendVoice(ReadOnlySpan<byte> opus, ushort seq)
    {
        if (opus.IsEmpty || opus.Length > MaxVoice) return;
        byte[] b = [(byte)Msg.Voice, 0, (byte)(seq >> 8), (byte)seq, .. opus];
        foreach (var g in All()) Send(g.Cipher, b, g.EndPoint);
    }

    public override void SetMuted(bool muted) { _muted = muted; Roster(); }

    public void SendText(int slot, string text)
    {
        if (All().FirstOrDefault(g => g.Slot == slot) is { } g) Send(g.Cipher, g.Texts.Add(text, NowMs), g.EndPoint);
    }

    /// <summary>Takes someone out, and changes the key so their invite can't bring them back.</summary>
    public void Kick(int slot)
    {
        if (All().FirstOrDefault(g => g.Slot == slot) is not { } g) return;
        for (int i = 0; i < 3; i++) Send(g.Cipher, Simple(Msg.Bye, (byte)VoiceEnd.Removed), g.EndPoint);
        lock (_lock) { foreach (var p in _punch.Values) p.Cipher.Dispose(); _punch.Clear(); }
        TogetherInvite? inv;
        lock (_lock) inv = _invite;
        Remove(g, removed: true);
        if (inv is null) return;
        SetInvite(TogetherInvite.New(inv.Candidates));
        foreach (var o in All()) SendText(o.Slot, "invite:" + Invite);
    }

    private void Remove(Guest g, bool removed)
    {
        lock (_lock) if (!_guests.Remove(g.Id)) return;
        g.Cipher.Dispose();
        Roster();
        Left?.Invoke(new VoiceMember(g.Slot, g.Name, g.Muted), removed);
    }

    protected override void Tick(double now)
    {
        _tick++;
        foreach (var g in All())
        {
            if (now - g.HeardMs > 12_000) { Remove(g, removed: false); continue; }
            foreach (var t in g.Texts.Due(now)) Send(g.Cipher, t, g.EndPoint);
            if (_tick % 10 == 0) Send(g.Cipher, Simple(Msg.Ping, 0, 0, 0, 0), g.EndPoint);
        }
        if (_tick % 20 == 0) Roster(); // in case one was lost
        KeyValuePair<ulong, (TogetherCipher Cipher, IReadOnlyList<Candidate> To, double Until)>[] punch;
        lock (_lock)
        {
            foreach (var p in _punch.Where(p => now > p.Value.Until).ToList()) { _punch.Remove(p.Key); p.Value.Cipher.Dispose(); }
            punch = [.. _punch];
        }
        foreach (var p in punch) foreach (var c in p.Value.To) Send(p.Value.Cipher, Simple(Msg.Punch), c.EndPoint);
    }

    public override void Dispose()
    {
        if (Running) foreach (var g in All()) for (int i = 0; i < 3; i++) Send(g.Cipher, Simple(Msg.Bye, (byte)VoiceEnd.HostLeft), g.EndPoint);
        base.Dispose();
        foreach (var g in All()) g.Cipher.Dispose();
        lock (_lock) { _guests.Clear(); foreach (var p in _punch.Values) p.Cipher.Dispose(); _punch.Clear(); }
    }
}

/// <summary>Everyone else: one connection, to the member carrying the party.</summary>
public sealed class VoiceGuest : VoiceLink
{
    private readonly TogetherInvite _invite;
    private readonly TogetherCipher _cipher;
    private readonly Reliable _texts = new();
    private volatile IPEndPoint? _host;
    private double _started, _heard = double.NaN;
    private bool _muted, _ended;
    private int _tick;

    public VoiceGuest(TogetherInvite invite, VoiceLinkOptions options) : base(options)
    {
        _invite = invite;
        _cipher = new TogetherCipher(invite.Key, invite.SessionId, BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)), isHost: false);
    }

    /// <summary>For the host: our addresses, so it can send to us too.</summary>
    public event Action<string>? ReplyReady;
    public event Action<int>? Joined;
    public event Action<VoiceEnd>? Ended;
    public int Slot { get; private set; } = -1;
    public bool IsJoined => Slot > 0 && !_ended;

    public void Start()
    {
        _started = NowMs;
        Run();
        _ = Task.Run(async () =>
        {
            try
            {
                var c = await GatherAsync(mapping: false);
                if (Running && !IsJoined) ReplyReady?.Invoke(new TogetherReply(_cipher.ConnectionId, c).Encode());
            }
            catch (Exception e) { Say(e.Message); }
        });
    }

    private void Send(ReadOnlySpan<byte> body) { if (_host is { } h) Send(_cipher, body, h); }

    protected override void Handle(ReadOnlySpan<byte> packet, byte[] body, IPEndPoint from)
    {
        if (!_cipher.Open(packet, body, out int n) || n == 0) return;
        var b = body.AsSpan(0, n);
        // Several paths may answer: stay on the first one that works.
        double now = NowMs;
        if (_host is null || now - _heard > 1500) _host = from;
        if (from.Equals(_host)) _heard = now;
        switch ((Msg)b[0])
        {
            case Msg.Welcome when n == 2 && b[1] is > 0 and < MaxMembers:
                bool fresh = Slot != b[1];
                Slot = b[1];
                if (fresh) { Say("joined"); Send(Simple(Msg.State, (byte)(_muted ? 1 : 0))); Joined?.Invoke(Slot); }
                break;
            case Msg.Punch when !IsJoined: Hello(from); break;
            case Msg.Roster: ReadRoster(b[1..]); break;
            case Msg.Ping when n == 5: b[0] = (byte)Msg.Pong; Send(b); break;
            case Msg.Voice when n > 4 && n <= 4 + MaxVoice && b[1] < MaxMembers && b[1] != Slot:
                OnVoice(b[1], BinaryPrimitives.ReadUInt16BigEndian(b[2..]), b[4..]);
                break;
            case Msg.Text when n > 5 && n <= 5 + MaxText:
                Send(VoiceHost.Ack(b));
                if (_texts.First(BinaryPrimitives.ReadUInt32BigEndian(b[1..]))) OnText(0, Encoding.UTF8.GetString(b[5..]));
                break;
            case Msg.Ack when n == 5: _texts.Acked(BinaryPrimitives.ReadUInt32BigEndian(b[1..])); break;
            case Msg.Bye when n == 2: End((VoiceEnd)b[1]); break;
        }
    }

    private void ReadRoster(ReadOnlySpan<byte> b)
    {
        var list = new List<VoiceMember>();
        while (b.Length >= 3 && list.Count < MaxMembers)
        {
            int len = b[2];
            if (b.Length < 3 + len || b[0] >= MaxMembers) return;
            list.Add(new VoiceMember(b[0], CleanName(Encoding.UTF8.GetString(b.Slice(3, len))), b[1] != 0));
            b = b[(3 + len)..];
        }
        if (StoreMembers(list)) MembersAreChanged();
    }

    private void Hello(IPEndPoint to) => Send(_cipher, [(byte)Msg.Hello, Version, .. Encoding.UTF8.GetBytes(CleanName(Options.Name))], to);

    public override void SendVoice(ReadOnlySpan<byte> opus, ushort seq)
    {
        if (!IsJoined || opus.IsEmpty || opus.Length > MaxVoice) return;
        Send([(byte)Msg.Voice, 0, (byte)(seq >> 8), (byte)seq, .. opus]);
    }

    public override void SetMuted(bool muted) { _muted = muted; if (IsJoined) Send(Simple(Msg.State, (byte)(muted ? 1 : 0))); }
    public void SendText(string text) => Send(_texts.Add(text, NowMs));

    protected override void Tick(double now)
    {
        _tick++;
        if (!IsJoined)
        {
            if (_tick % 3 == 0) foreach (var c in _invite.Candidates) Hello(c.EndPoint);
            if (now - _started > 30_000) End(VoiceEnd.Unreachable);
            return;
        }
        if (now - _heard > 3000 && _tick % 5 == 0)
        {
            foreach (var c in _invite.Candidates) Hello(c.EndPoint);
            if (_host is { } h) Hello(h);
        }
        if (now - _heard > 25_000) { End(VoiceEnd.Lost); return; }
        foreach (var t in _texts.Due(now)) Send(t);
        if (_tick % 10 == 0) { Send(Simple(Msg.Ping, 0, 0, 0, 0)); Send(Simple(Msg.State, (byte)(_muted ? 1 : 0))); }
    }

    private void End(VoiceEnd why)
    {
        if (_ended) return;
        _ended = true;
        Running = false;
        Ended?.Invoke(why);
    }

    public override void Dispose()
    {
        if (IsJoined) for (int i = 0; i < 3; i++) Send(Simple(Msg.Bye, (byte)VoiceEnd.Left));
        _ended = true;
        base.Dispose();
        _cipher.Dispose();
    }
}
