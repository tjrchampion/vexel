using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using XStream.Core.Xbox;

namespace XStream.Core.Pc;

/// <summary>Numbers for the stream menu and the log, since the last call.</summary>
public sealed record PcStreamStats(double Kbps, long VideoPackets, long Recovered, long FramesLost, long FramesOut,
    long AudioPackets, long AudioRecovered, double ControlRttMs);

/// <summary>
/// One stream from a gaming PC (Sunshine, or another GameStream host): starts or resumes the app over HTTPS, sets the
/// stream up over RTSP, then receives video (RTP + FEC on its own UDP socket), audio (RTP, decrypted) and the control
/// stream (ENet: rumble and "stream ended" in; controller, keyboard and mouse out, encrypted when the host offers it).
///
/// Events are raised on the receiving threads. <see cref="StartAsync"/> returns once everything is connected; the
/// first picture follows within a frame or two.
/// </summary>
public sealed class PcStreamClient : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Socket? _video, _audio;
    private EnetClient? _control;
    private AesGcm? _controlAes;
    private bool _encryptControl;
    private uint _controlSeq;
    private readonly object _sendGate = new();
    private readonly PcVideoAssembler _assembler = new();
    private PcAudioReceiver? _audioRx;
    private volatile bool _stopped;
    private readonly List<Thread> _threads = [];
    private long _videoBytes;
    private double _lastStatsMs, _lastKeyRequestMs = double.NegativeInfinity;
    private string _endReason = "";

    public double NowMs => _clock.Elapsed.TotalMilliseconds;
    public event Action<PcFrame, double>? Frame;
    public event Action<byte[], ushort>? Audio;
    /// <summary>Rumble for a controller: (pad, low motor 0..1, high motor 0..1).</summary>
    public event Action<int, float, float>? Rumble;
    /// <summary>Trigger rumble: (pad, left 0..1, right 0..1).</summary>
    public event Action<int, float, float>? TriggerRumble;
    /// <summary>The stream ended from the PC's side (or the connection was lost): why, in words.</summary>
    public event Action<string>? Ended;
    /// <summary>The codec agreed with the PC, just before it starts sending (switch the decoder to it).</summary>
    public event Action<XStream.Core.Video.VideoCodec>? CodecChosen;
    /// <summary>The PC turned HDR on or off (its display's HDR mode): the picture is PQ / BT.2020 while on.</summary>
    public event Action<bool>? HdrModeChanged;
    /// <summary>This stream asked for HDR (HEVC Main10).</summary>
    public bool Hdr { get; private set; }
    public event Action<string>? Log;

    public int AppId { get; private set; }
    public PcDescribe? Describe { get; private set; }
    public uint Encryption { get; private set; }
    public bool Running => !_stopped && _control is not null;

    /// <summary>
    /// Start (or resume) <paramref name="appId"/> and connect. If a different app is running on the PC it's an error
    /// unless <paramref name="quitOther"/> (then it's quit first).
    /// </summary>
    public async Task StartAsync(GameStreamClient api, int appId, PcLaunchOptions o, int packetSize = 1392, bool quitOther = false, CancellationToken ct = default)
    {
        AppId = appId;
        var info = await api.ServerInfoAsync(ct);
        if (!api.HasPin) throw new GameStreamException(401, "Pair with this PC first");
        PcSessionUrl url;
        if (info.CurrentGame != 0 && info.CurrentGame != appId)
        {
            if (!quitOther) throw new GameStreamException(0, "Another app is running on the PC. Quit it first.");
            Log?.Invoke($"Quitting app {info.CurrentGame} on the PC first");
            await api.CancelAsync(ct);
            info = info with { CurrentGame = 0 };
        }
        // HDR only from a host that can encode HEVC Main10 (Sunshine's codec bit 0x200).
        if (o.Hdr && (info.CodecModeSupport & 0x200) == 0)
        {
            Log?.Invoke(info.CodecModeSupport == 0 ? "HDR: the PC doesn't say which codecs it has; streaming in SDR" : "HDR: the PC can't encode HEVC Main10; streaming in SDR");
            o = o with { Hdr = false };
        }
        Hdr = o.Hdr;
        if (info.CurrentGame == appId)
        {
            Log?.Invoke("Resuming the app already running on the PC");
            url = await api.ResumeAsync(o, ct);
        }
        else
        {
            Log?.Invoke($"Starting app {appId} on the PC ({o.Width}x{o.Height} at {o.Fps} fps, {o.BitrateKbps / 1000.0:F0} Mbps)");
            url = await api.LaunchAsync(appId, o, ct);
        }
        if (url.Encrypted) throw new GameStreamException(0, "This PC wants encrypted RTSP, which Vexel doesn't do yet. Update Sunshine, or report this.");
        int rtspPort = Uri.TryCreate(url.Url, UriKind.Absolute, out var u) && u.Port > 0 ? u.Port : GameStreamPorts.Rtsp;
        var addr = await Resolve(api.Address, ct);

        // Our sockets first, so nothing the PC sends is missed.
        _video = Udp(addr.AddressFamily);
        _audio = Udp(addr.AddressFamily);
        string localIp = LocalIpFor(addr);

        var rtsp = new PcRtspClient(api.Address, rtspPort) { Log = m => Log?.Invoke(m) };
        PcStreamPorts ports = null!;
        uint enc = 0;
        (Describe, ports) = await rtsp.SetUpAsync(d =>
        {
            // Encrypt what the host can: the control stream (keystrokes) and audio. Video encryption isn't supported.
            enc = d.EncryptionSupported & (PcEncryption.Control | PcEncryption.Audio);
            if ((d.EncryptionRequested & PcEncryption.Video) != 0)
                throw new GameStreamException(0, "This PC insists on encrypted video, which Vexel doesn't do yet. In Sunshine, set encryption to \"when supported\" for this network.");
            // The decoder switches now, before PLAY: the first frame is already in the agreed codec.
            CodecChosen?.Invoke(Hdr ? XStream.Core.Video.VideoCodec.Hevc : XStream.Core.Video.VideoCodec.H264);
            return PcRtspClient.Announce(localIp, o, packetSize, enc);
        }, ct);
        Encryption = enc;
        Log?.Invoke(Hdr ? "Video: HEVC Main10, HDR when the PC's display is in HDR mode" : "Video: H.264");
        Log?.Invoke($"Stream set up: video {ports.Video}, audio {ports.Audio}, control {ports.Control}" +
                    $"{(Describe.IsSunshine ? ", Sunshine" : "")}, encryption {(enc == 0 ? "off" : string.Join("+", new[] { (enc & 1) != 0 ? "control" : null, (enc & 4) != 0 ? "audio" : null }.Where(x => x is not null)))}");

        _audioRx = new PcAudioReceiver((enc & PcEncryption.Audio) != 0 ? o.RiKey : null, o.RiKeyId);
        _audioRx.Output = (opus, seq) => Audio?.Invoke(opus, seq);
        _assembler.Output = f => Frame?.Invoke(f, NowMs);
        _encryptControl = (enc & PcEncryption.Control) != 0;
        _controlAes = new AesGcm(o.RiKey, 16);

        var videoAt = new IPEndPoint(addr, ports.Video);
        var audioAt = new IPEndPoint(addr, ports.Audio);
        Run("vexel-pc-video", () => ReceiveLoop(_video, p => { Interlocked.Add(ref _videoBytes, p.Length); _assembler.Add(p, NowMs); }));
        Run("vexel-pc-audio", () => ReceiveLoop(_audio, p => _audioRx.Add(p)));
        // Pings tell the PC where to send (its answer goes to the address and port they come from) and keep NAT open.
        Run("vexel-pc-ping", () =>
        {
            uint n = 0;
            while (!_stopped)
            {
                n++;
                try
                {
                    _video.SendTo(Ping(ports.VideoPing, n), videoAt);
                    _audio.SendTo(Ping(ports.AudioPing, n), audioAt);
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { return; }
                Thread.Sleep(n < 10 ? 50 : 500);
            }
        });

        _control = new EnetClient(new IPEndPoint(addr, ports.Control));
        _control.Received += OnControl;
        _control.Disconnected += timedOut => End(timedOut ? "Lost the connection to the PC" : "The PC ended the stream");
        await Task.Run(() => _control.Connect(ports.ConnectData, PcControl.ChannelCount, TimeSpan.FromSeconds(10)), ct);
        Log?.Invoke("Control stream connected");
        SendControl(PcControl.StartA, [0, 0]);
        SendControl(PcControl.StartB, [0]);
        SendInput(PcInput.Arrival(0, triggerRumble: true));
        // Periodic ping on the control stream, as the hosts expect from a live client.
        Run("vexel-pc-control", () =>
        {
            while (!_stopped)
            {
                Thread.Sleep(100);
                if (_stopped) return;
                SendControl(PcControl.PeriodicPing, new byte[8]);
                // Waiting a long time for the first picture (or a keyframe after a loss): ask again.
                if (_assembler.TakeKeyframeRequest()) RequestKeyframe();
            }
        });
    }

    private static async Task<IPAddress> Resolve(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip)) return ip;
        var all = await Dns.GetHostAddressesAsync(host, ct);
        return all.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? all.First();
    }

    private static Socket Udp(AddressFamily family)
    {
        var s = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        s.ReceiveBufferSize = 4 * 1024 * 1024; // a keyframe arrives as a burst of hundreds of packets
        s.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        return s;
    }

    private static string LocalIpFor(IPAddress remote)
    {
        try
        {
            using var s = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(remote, 9);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return remote.AddressFamily == AddressFamily.InterNetworkV6 ? "::1" : "0.0.0.0"; }
    }

    /// <summary>Sunshine's ping: its 16-character payload from SETUP and a counter (big-endian); older hosts: "PING".</summary>
    public static byte[] Ping(string? payload, uint n)
    {
        if (string.IsNullOrEmpty(payload)) return "PING"u8.ToArray();
        var p = new byte[20];
        Encoding.ASCII.GetBytes(payload.PadRight(16)[..16], p);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(16), n);
        return p;
    }

    private void Run(string name, Action body)
    {
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) when (_stopped || ex is ObjectDisposedException) { }
            catch (Exception ex) { Log?.Invoke($"{name}: {ex.Message}"); }
        }) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        _threads.Add(t);
        t.Start();
    }

    private void ReceiveLoop(Socket s, Action<byte[]> handle)
    {
        var buf = new byte[65536];
        while (!_stopped)
        {
            int n;
            try
            {
                if (!s.Poll(100_000, SelectMode.SelectRead)) continue;
                n = s.Receive(buf);
            }
            catch (SocketException) { continue; } // ICMP "unreachable" before the host starts sending
            catch (ObjectDisposedException) { return; }
            if (n > 0) handle(buf[..n]);
        }
    }

    private void OnControl(byte channel, byte[] data)
    {
        byte[]? plain = data;
        if (data.Length >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(data) == PcControl.Encrypted)
        {
            lock (_sendGate) plain = _controlAes is null ? null : PcControl.Open(_controlAes, data, fromClient: false);
            if (plain is null) { Log?.Invoke("Control: a message that didn't decrypt"); return; }
        }
        if (PcControl.ParsePlain(plain) is not { } m) return;
        switch (m.Type)
        {
            case PcControl.Rumble when PcControl.ParseRumble(m.Payload) is { } r:
                Rumble?.Invoke(r.Pad, r.Low / 65535f, r.High / 65535f);
                break;
            case PcControl.RumbleTriggers when PcControl.ParseTriggerRumble(m.Payload) is { } t:
                TriggerRumble?.Invoke(t.Pad, t.Left / 65535f, t.Right / 65535f);
                break;
            case PcControl.HdrMode when m.Payload.Length >= 1:
                Log?.Invoke(m.Payload[0] != 0 ? "The PC turned HDR on" : "The PC turned HDR off");
                HdrModeChanged?.Invoke(m.Payload[0] != 0);
                break;
            case PcControl.Termination or PcControl.TerminationExtended:
                End(PcControl.TerminationReason(m.Payload));
                break;
        }
    }

    private void End(string why)
    {
        if (_stopped || _endReason.Length > 0) return;
        _endReason = why;
        Log?.Invoke("Stream ended: " + why);
        Ended?.Invoke(why);
    }

    // ---- Sending ----------------------------------------------------------------------------------------

    private void SendControl(ushort type, ReadOnlySpan<byte> payload)
    {
        var c = _control;
        if (c is null || _stopped) return;
        var plain = PcControl.Plain(type, payload);
        byte[] msg;
        lock (_sendGate)
            msg = _encryptControl && _controlAes is not null ? PcControl.Seal(_controlAes, _controlSeq++, fromClient: true, plain) : plain;
        c.Connection.SendReliable(PcControl.ChannelGeneric, msg);
    }

    private void SendInput(byte[] packet) => SendControl(PcControl.InputData, packet);

    public void SendGamepad(in GamepadState s, int activeMask = 1) => SendInput(PcInput.Controller(s, activeMask));
    public void SendKey(byte vk, bool down, byte modifiers = 0) => SendInput(PcInput.Key(vk, down, modifiers));
    public void SendMouseMove(int dx, int dy) { if (dx != 0 || dy != 0) SendInput(PcInput.MouseMove(dx, dy)); }
    public void SendMouseButton(byte button, bool down) => SendInput(PcInput.MouseButton(button, down));
    public void SendWheel(int amount) { if (amount != 0) SendInput(PcInput.Wheel(amount)); }
    public void SendControllerArrival(int index) => SendInput(PcInput.Arrival(index, true));

    /// <summary>Ask the PC for a keyframe (at most every half second).</summary>
    public void RequestKeyframe()
    {
        double now = NowMs;
        if (now - _lastKeyRequestMs < 500) return;
        _lastKeyRequestMs = now;
        SendControl(PcControl.IdrRequest, [0, 0]);
    }

    public PcStreamStats TakeStats()
    {
        double now = NowMs, dt = Math.Max(1, now - _lastStatsMs);
        _lastStatsMs = now;
        long bytes = Interlocked.Exchange(ref _videoBytes, 0);
        return new PcStreamStats(bytes * 8 / dt, _assembler.Packets, _assembler.Recovered, _assembler.FramesLost, _assembler.FramesOut,
            _audioRx?.Packets ?? 0, _audioRx?.Recovered ?? 0, _control?.Connection.RttMs ?? 0);
    }

    /// <summary>Leave the stream (the app keeps running on the PC; quit it with <see cref="GameStreamClient.CancelAsync"/>).</summary>
    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        try { _control?.Dispose(); } catch { }
        try { _video?.Dispose(); } catch { }
        try { _audio?.Dispose(); } catch { }
        foreach (var t in _threads) if (t != Thread.CurrentThread && t.IsAlive) t.Join(300);
        _audioRx?.Dispose();
        lock (_sendGate) { _controlAes?.Dispose(); _controlAes = null; }
    }

    public void Dispose() => Stop();
}
