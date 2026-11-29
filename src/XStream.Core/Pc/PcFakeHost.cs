using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Concentus.Enums;
using Concentus.Structs;
using XStream.Core.Video;

namespace XStream.Core.Pc;

public sealed record PcFakeHostOptions
{
    public string Name { get; init; } = "Fake PC";
    public IPAddress Bind { get; init; } = IPAddress.Loopback;
    /// <summary>0: any free port (tests). The CLI uses the real GameStream ports.</summary>
    public int HttpPort { get; init; }
    public int HttpsPort { get; init; }
    public int RtspPort { get; init; }
    public int VideoPort { get; init; }
    public int AudioPort { get; init; }
    public int ControlPort { get; init; }
    /// <summary>The PIN to expect; null: wait for <see cref="PcFakeHost.EnterPin"/> (as a real PC waits for the user).</summary>
    public string? Pin { get; init; }
    public IReadOnlyList<PcApp> Apps { get; init; } = [new(1, "Desktop"), new(2, "Steam Big Picture"), new(3, "Forza Horizon 5")];
    public int FecPercent { get; init; } = 20;
    /// <summary>Drop this data shard of the second frame (-1: none) so the client has to rebuild it from parity.</summary>
    public int DropShardInSecondFrame { get; init; } = 1;
    /// <summary>Drop this audio packet (sequence number; -1: none) so the client rebuilds it from audio FEC.</summary>
    public int DropAudioSeq { get; init; } = 5;
    /// <summary>Encryption the host offers / insists on (<see cref="PcEncryption"/> bits).</summary>
    public uint EncryptionSupported { get; init; } = PcEncryption.Control | PcEncryption.Audio;
    public uint EncryptionRequested { get; init; } = PcEncryption.Control;
    /// <summary>Picture size in 16-pixel macroblocks (the test pattern).</summary>
    public int WidthMbs { get; init; } = 20;
    public int HeightMbs { get; init; } = 12;
    /// <summary>Frames to send, then stop (0: keep going until the stream ends).</summary>
    public int Frames { get; init; }
    /// <summary>
    /// HDR: the host offers HEVC Main10, and when a client asks for HDR it sends these frames (Annex-B HEVC, with
    /// whether each is a keyframe) and the "HDR on" control message. Null: H.264 only.
    /// </summary>
    public IReadOnlyList<(byte[] Data, bool Key)>? HevcFrames { get; init; }
}

/// <summary>
/// A pretend gaming PC for tests and `xstream pc fake-host`: speaks enough GameStream for the client to be tested
/// end to end without hardware. serverinfo and PIN pairing (checking the client's crypto with
/// <see cref="PcPairingServer"/>), HTTPS with client certificates, applist / appasset / launch / resume / cancel,
/// RTSP, a control stream over ENet (encrypted as negotiated: input in, rumble and termination out), H.264 test
/// pattern video with Reed–Solomon FEC (one data packet of the second frame deliberately dropped), and Opus audio
/// with FEC (one packet dropped), encrypted when negotiated.
/// </summary>
public sealed class PcFakeHost : IDisposable
{
    private readonly PcFakeHostOptions _o;
    private readonly TcpListener _http, _https, _rtsp;
    private readonly Socket _video, _audio;
    private readonly EnetServer _control;
    private readonly X509Certificate2 _cert;
    private readonly RSA _key;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<byte[]> _paired = [];
    private PcPairingServer? _pairing;
    private readonly TaskCompletionSource<string> _pin = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[] _riKey = new byte[16];
    private int _riKeyId;
    private uint _encryption;
    private int _packetSize = 1024;
    private int _currentGame;
    private volatile bool _streaming;
    private EndPoint? _videoPeer, _audioPeer;
    private string _videoPing = "", _audioPing = "";
    private const uint ConnectData = 0x1234ABCD;
    private volatile bool _keyframeWanted;

    public string UniqueId { get; } = Guid.NewGuid().ToString().ToUpperInvariant();
    public int HttpPort => ((IPEndPoint)_http.LocalEndpoint).Port;
    public int HttpsPort => ((IPEndPoint)_https.LocalEndpoint).Port;
    public int RtspPort => ((IPEndPoint)_rtsp.LocalEndpoint).Port;
    public int VideoPort => ((IPEndPoint)_video.LocalEndPoint!).Port;
    public int AudioPort => ((IPEndPoint)_audio.LocalEndPoint!).Port;
    public int ControlPort => _control.Port;

    // What happened, for tests and the CLI.
    public event Action<string>? Log;
    public ConcurrentQueue<string> Inputs { get; } = new();
    public int VideoPacketsSent, VideoPacketsDropped, AudioPacketsSent, AudioPacketsDropped, FramesSent, KeyframeRequests;
    public string? LastAnnounce { get; private set; }
    public string? LastLaunchMode { get; private set; }
    /// <summary>The launch request's hdrMode ("1" when the client asked for HDR), or null.</summary>
    public string? LastHdrMode { get; private set; }
    /// <summary>The client asked for HDR in its stream settings (HEVC, HDR dynamic range).</summary>
    private bool HdrAsked => LastAnnounce is { } a && PcRtspClient.AnnounceValue(a, "x-nv-video[0].dynamicRangeMode") == "1"
                             && PcRtspClient.AnnounceValue(a, "x-nv-vqos[0].bitStreamFormat") == "1" && _o.HevcFrames is not null;
    private bool _hdrSent;
    public bool ControlEncrypted => (_encryption & PcEncryption.Control) != 0;
    public bool AudioEncrypted => (_encryption & PcEncryption.Audio) != 0;
    public int PairedClients { get { lock (_paired) return _paired.Count; } }
    public int CurrentGame => _currentGame;

    public PcFakeHost(PcFakeHostOptions? options = null)
    {
        _o = options ?? new PcFakeHostOptions();
        var (certPem, keyPem) = PcIdentity.Create("Sunshine Gamestream Host");
        _key = RSA.Create();
        _key.ImportFromPem(keyPem);
        _cert = PcIdentity.WithKey(X509Certificate2.CreateFromPem(certPem), _key);
        if (_o.Pin is { } p) _pin.TrySetResult(p);
        _http = new TcpListener(_o.Bind, _o.HttpPort); _http.Start();
        _https = new TcpListener(_o.Bind, _o.HttpsPort); _https.Start();
        _rtsp = new TcpListener(_o.Bind, _o.RtspPort); _rtsp.Start();
        _video = new Socket(_o.Bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _video.Bind(new IPEndPoint(_o.Bind, _o.VideoPort));
        _audio = new Socket(_o.Bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        _audio.Bind(new IPEndPoint(_o.Bind, _o.AudioPort));
        _control = new EnetServer(_o.Bind, _o.ControlPort);
        _control.Received += OnControl;
        _control.Accepted += c => Say($"Control stream connected (connect data 0x{c.ConnectData:X8})");
        _control.Disconnected += t => { Say(t ? "Control stream timed out" : "Client left the stream"); _streaming = false; };
        _ = Accept(_http, false);
        _ = Accept(_https, true);
        _ = AcceptRtsp();
        new Thread(VideoLoop) { IsBackground = true, Name = "fake-pc-video" }.Start();
        new Thread(AudioLoop) { IsBackground = true, Name = "fake-pc-audio" }.Start();
    }

    private void Say(string m) => Log?.Invoke(m);

    /// <summary>The user typed the PIN on the PC's web page.</summary>
    public void EnterPin(string pin) => _pin.TrySetResult(pin);

    // ---- HTTP / HTTPS ------------------------------------------------------------------------------------

    private async Task Accept(TcpListener l, bool secure)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(() => Serve(c, secure));
        }
    }

    private async Task Serve(TcpClient c, bool secure)
    {
        using var _ = c;
        try
        {
            Stream s = c.GetStream();
            X509Certificate2? client = null;
            if (secure)
            {
                var ssl = new SslStream(s, false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert, ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true,
                }, _cts.Token);
                if (ssl.RemoteCertificate is { } rc) client = X509CertificateLoader.LoadCertificate(rc.GetRawCertData());
                s = ssl;
            }
            while (true)
            {
                var req = await ReadHttp(s);
                if (req is null) return;
                var (status, type, body) = await Handle(req.Value.Path, req.Value.Query, secure, client);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await s.WriteAsync(head, _cts.Token);
                await s.WriteAsync(body, _cts.Token);
                await s.FlushAsync(_cts.Token);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException or SocketException or TimeoutException) { }
        catch (Exception ex) { Say("HTTP: " + ex.Message); }
    }

    private static async Task<(string Path, Dictionary<string, string> Query)?> ReadHttp(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await s.ReadAsync(one) == 0) return null;
            sb.Append((char)one[0]);
            if (sb.Length > 32 * 1024) return null;
        }
        var target = sb.ToString().Split("\r\n")[0].Split(' ') is { Length: >= 2 } parts ? parts[1] : "/";
        int q = target.IndexOf('?');
        var path = (q < 0 ? target : target[..q]).Trim('/');
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (q >= 0)
            foreach (var kv in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int e = kv.IndexOf('=');
                if (e > 0) query[kv[..e]] = Uri.UnescapeDataString(kv[(e + 1)..]);
            }
        return (path, query);
    }

    private bool IsPaired(X509Certificate2? c)
    {
        if (c is null) return false;
        lock (_paired) return _paired.Any(p => p.AsSpan().SequenceEqual(c.RawData));
    }

    private static (int, string, byte[]) Xml(string xml) => (200, "application/xml", Encoding.UTF8.GetBytes(xml));

    private async Task<(int Status, string Type, byte[] Body)> Handle(string path, Dictionary<string, string> q, bool secure, X509Certificate2? client)
    {
        string? Q(string k) => q.TryGetValue(k, out var v) ? v : null;
        bool paired = secure && IsPaired(client);
        switch (path)
        {
            case "serverinfo":
                return Xml(GameStreamXml.Answer(("hostname", _o.Name), ("appversion", "7.1.431.-1"), ("GfeVersion", "3.23.0.74"),
                    ("uniqueid", UniqueId), ("HttpsPort", HttpsPort), ("ExternalPort", HttpPort), ("mac", "00:11:22:33:44:55"),
                    ("LocalIP", _o.Bind.ToString()), ("ServerCodecModeSupport", _o.HevcFrames is not null ? 0x301 : 1), ("PairStatus", paired ? 1 : 0),
                    ("currentgame", _currentGame), ("state", _currentGame != 0 ? "SUNSHINE_SERVER_BUSY" : "SUNSHINE_SERVER_FREE")));
            case "pair" when !secure:
                if (Q("phrase") == "getservercert")
                {
                    Say("Pairing: waiting for the PIN");
                    var pin = await _pin.Task.WaitAsync(TimeSpan.FromMinutes(3), _cts.Token);
                    _pairing = new PcPairingServer(_cert, _key, pin);
                    return Xml(GameStreamXml.Answer(("paired", 1), ("plaincert", _pairing.GetServerCert(Q("salt") ?? "", Q("clientcert") ?? ""))));
                }
                if (_pairing is null) return Xml(GameStreamXml.Answer(("paired", 0)));
                if (Q("clientchallenge") is { } cc) return Xml(GameStreamXml.Answer(("paired", 1), ("challengeresponse", _pairing.ClientChallenge(cc))));
                if (Q("serverchallengeresp") is { } sr) return Xml(GameStreamXml.Answer(("paired", 1), ("pairingsecret", _pairing.ServerChallengeResponse(sr))));
                if (Q("clientpairingsecret") is { } cs)
                {
                    bool ok = _pairing.ClientPairingSecret(cs);
                    if (ok && _pairing.ClientCertificate is { } pc) lock (_paired) _paired.Add(pc.RawData);
                    Say(ok ? "Pairing: client paired" : "Pairing: wrong PIN or bad signature");
                    return Xml(GameStreamXml.Answer(("paired", ok ? 1 : 0)));
                }
                return Xml(GameStreamXml.Answer(("paired", 0)));
            case "pair" when secure:
                return Xml(GameStreamXml.Answer(("paired", paired && Q("phrase") == "pairchallenge" ? 1 : 0)));
            case "unpair":
                lock (_paired) _paired.Clear();
                return Xml(GameStreamXml.Answer());
        }
        if (!paired) return (401, "application/xml", Encoding.UTF8.GetBytes(GameStreamXml.Error(401, "The client is not authorized. Certificate verification failed.")));
        switch (path)
        {
            case "applist":
                return Xml(GameStreamXml.AppList(_o.Apps));
            case "appasset":
                return (200, "image/png", TinyPng);
            case "launch" or "resume":
            {
                if (path == "launch")
                {
                    if (!int.TryParse(Q("appid"), out var id) || _o.Apps.All(a => a.Id != id)) return Xml(GameStreamXml.Error(404, "No such app"));
                    if (_currentGame != 0 && _currentGame != id) return Xml(GameStreamXml.Error(400, "An app is already running"));
                    _currentGame = id;
                }
                else if (_currentGame == 0) return Xml(GameStreamXml.Error(503, "Nothing to resume"));
                _riKey = PcPairing.Unhex(Q("rikey"));
                _aes?.Dispose(); _aes = null; _hostSeq = 0; // a new session key
                _riKeyId = int.Parse(Q("rikeyid") ?? "0", CultureInfo.InvariantCulture);
                LastLaunchMode = Q("mode");
                LastHdrMode = Q("hdrMode");
                Say($"{(path == "launch" ? "Launching" : "Resuming")} app {_currentGame} at {LastLaunchMode}");
                var host = _o.Bind.Equals(IPAddress.Any) ? "127.0.0.1" : _o.Bind.ToString();
                return Xml(GameStreamXml.Answer(("sessionUrl0", $"rtsp://{host}:{RtspPort}"), (path == "launch" ? "gamesession" : "resume", 1)));
            }
            case "cancel":
                Say($"Quitting app {_currentGame}");
                _currentGame = 0;
                Terminate();
                return Xml(GameStreamXml.Answer(("cancel", 1)));
        }
        return (404, "application/xml", Encoding.UTF8.GetBytes(GameStreamXml.Error(404, "Not found")));
    }

    // A 1x1 PNG: box art.
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // ---- RTSP --------------------------------------------------------------------------------------------

    private async Task AcceptRtsp()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _rtsp.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(async () =>
            {
                using var _ = c;
                try
                {
                    var s = c.GetStream();
                    var req = await RtspMessage.ReadAsync(s, _cts.Token);
                    if (req is null) return;
                    var resp = Rtsp(req);
                    resp.Headers["CSeq"] = req["CSeq"] ?? "0";
                    await s.WriteAsync(Encoding.UTF8.GetBytes(resp.ToText()), _cts.Token);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            });
        }
    }

    private static string PingPayload() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    private RtspMessage Rtsp(RtspMessage req)
    {
        var ok = new RtspMessage { StartLine = "RTSP/1.0 200 OK" };
        switch (req.Method)
        {
            case "OPTIONS": return ok;
            case "DESCRIBE":
                return new RtspMessage
                {
                    StartLine = "RTSP/1.0 200 OK",
                    Body = $"a=x-ss-general.featureFlags:0\r\na=x-ss-general.encryptionSupported:{_o.EncryptionSupported}\r\n" +
                           $"a=x-ss-general.encryptionRequested:{_o.EncryptionRequested}\r\na=fmtp:97 surround-params=21101\r\n",
                };
            case "SETUP":
            {
                ok.Headers["Session"] = "DEADBEEFCAFE;timeout = 90";
                if (req.Target.Contains("audio")) { _audioPing = PingPayload(); ok.Headers["Transport"] = $"server_port={AudioPort}"; ok.Headers["X-SS-Ping-Payload"] = _audioPing; }
                else if (req.Target.Contains("video")) { _videoPing = PingPayload(); ok.Headers["Transport"] = $"server_port={VideoPort}"; ok.Headers["X-SS-Ping-Payload"] = _videoPing; }
                else { ok.Headers["Transport"] = $"server_port={ControlPort}"; ok.Headers["X-SS-Connect-Data"] = ConnectData.ToString(CultureInfo.InvariantCulture); }
                return ok;
            }
            case "ANNOUNCE":
                LastAnnounce = req.Body;
                _packetSize = int.TryParse(PcRtspClient.AnnounceValue(req.Body, "x-nv-video[0].packetSize"), out var ps) ? ps : 1024;
                _encryption = uint.TryParse(PcRtspClient.AnnounceValue(req.Body, "x-ss-general.encryptionEnabled"), out var en) ? en : 0;
                if ((_o.EncryptionRequested & ~_encryption) != 0)
                    return new RtspMessage { StartLine = "RTSP/1.0 403 Forbidden" };
                return ok;
            case "PLAY":
                _streaming = true;
                _keyframeWanted = true;
                Say("Streaming");
                return ok;
        }
        return new RtspMessage { StartLine = "RTSP/1.0 404 Not Found" };
    }

    // ---- Video and audio ---------------------------------------------------------------------------------

    /// <summary>Wait for the client's ping on a media socket (the answer goes where it came from).</summary>
    private EndPoint? WaitPing(Socket s, Func<string> payload)
    {
        var buf = new byte[256];
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                if (!s.Poll(50_000, SelectMode.SelectRead)) continue;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = s.ReceiveFrom(buf, ref from);
                string p = payload();
                bool good = n == 4 && Encoding.ASCII.GetString(buf, 0, 4) == "PING" || n == 20 && p.Length > 0 && Encoding.ASCII.GetString(buf, 0, 16) == p.PadRight(16)[..16];
                if (good && _streaming) return from;
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { return null; }
        }
        return null;
    }

    private void Drain(Socket s)
    {
        var buf = new byte[256];
        try { while (s.Available > 0) s.Receive(buf); } catch { }
    }

    private static List<(byte[] Data, bool Key)> Frames(int wMbs, int hMbs)
    {
        var stream = TestPattern.Stream(wMbs, hMbs, 120, 60, (x, y) => ((byte)(60 + (x * 9) % 160), (byte)(90 + y * 7), (byte)(170 - x * 3)));
        var frames = new List<(byte[], bool)>();
        var cur = new MemoryStream();
        bool hasSlice = false, key = false;
        var starts = new List<int>();
        for (int i = 0; i + 3 < stream.Length; i++)
            if (stream[i] == 0 && stream[i + 1] == 0 && stream[i + 2] == 0 && stream[i + 3] == 1) { starts.Add(i); i += 3; }
        for (int n = 0; n < starts.Count; n++)
        {
            int a = starts[n], b = n + 1 < starts.Count ? starts[n + 1] : stream.Length;
            int type = stream[a + 4] & 0x1F;
            bool slice = type is 1 or 5;
            if ((slice || type is 7) && hasSlice) { frames.Add((cur.ToArray(), key)); cur = new MemoryStream(); hasSlice = false; key = false; }
            cur.Write(stream, a, b - a);
            if (slice) { hasSlice = true; key |= type == 5; }
        }
        if (cur.Length > 0) frames.Add((cur.ToArray(), key));
        return frames;
    }

    private void VideoLoop()
    {
        var h264 = Frames(_o.WidthMbs, _o.HeightMbs);
        while (!_cts.IsCancellationRequested)
        {
            _videoPeer = WaitPing(_video, () => _videoPing);
            if (_videoPeer is null) return;
            var frames = HdrAsked ? [.. _o.HevcFrames!] : h264;
            Say($"Video: sending to {_videoPeer}");
            ushort seq = 0; uint packetIndex = 0, frameIndex = 0;
            int at = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (_streaming && !_cts.IsCancellationRequested)
            {
                Drain(_video); // later pings
                if (_keyframeWanted) { _keyframeWanted = false; at = 0; } // the pattern restarts at its keyframe
                var (data, key) = frames[at];
                at = (at + 1) % frames.Count;
                frameIndex++;
                var packets = PcVideoPacket.Packetize(data, frameIndex, key, _packetSize, _o.FecPercent, ref seq, ref packetIndex, frameIndex * 1500);
                int dataShards = packets.Count(p => PcVideoPacket.Parse(p)!.Value.Flags != 0);
                for (int i = 0; i < packets.Count; i++)
                {
                    if (frameIndex == 2 && _o.DropShardInSecondFrame >= 0 && i == Math.Min(_o.DropShardInSecondFrame, dataShards - 1)) { Interlocked.Increment(ref VideoPacketsDropped); continue; }
                    try { _video.SendTo(packets[i], _videoPeer); } catch (SocketException) { } catch (ObjectDisposedException) { return; }
                    Interlocked.Increment(ref VideoPacketsSent);
                }
                Interlocked.Increment(ref FramesSent);
                if (_o.Frames > 0 && FramesSent >= _o.Frames) { while (_streaming && !_cts.IsCancellationRequested) Thread.Sleep(20); break; }
                double next = frameIndex * 1000.0 / 60;
                while (clock.Elapsed.TotalMilliseconds < next) Thread.Sleep(1);
            }
        }
    }

    private void AudioLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            _audioPeer = WaitPing(_audio, () => _audioPing);
            if (_audioPeer is null) return;
            Say($"Audio: sending to {_audioPeer}{(AudioEncrypted ? " (encrypted)" : "")}");
            // Constant bitrate, so each block's packets are the same size and FEC can cover them.
            var enc = new OpusEncoder(48_000, 2, OpusApplication.OPUS_APPLICATION_AUDIO) { Bitrate = 96_000, UseVBR = false };
            var pcm = new short[240 * 2];
            var outBuf = new byte[1275];
            long sample = 0;
            ushort seq = 0;
            uint ssrc = 0;
            var block = new List<byte[]>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            double next = 0;
            while (_streaming && !_cts.IsCancellationRequested)
            {
                Drain(_audio);
                for (int i = 0; i < 240; i++, sample++)
                    pcm[2 * i] = pcm[2 * i + 1] = (short)(Math.Sin(2 * Math.PI * 440 * sample / 48_000.0) * 3000);
                int n = enc.Encode(pcm, 0, 240, outBuf, 0, outBuf.Length);
                var opus = outBuf.AsSpan(0, n).ToArray();
                var payload = AudioEncrypted ? PcAudioPacket.Encrypt(_riKey, _riKeyId, seq, opus) : opus;
                uint ts = (uint)(seq * 5);
                if (seq % 4 == 0) block.Clear();
                block.Add(payload);
                if (seq == _o.DropAudioSeq) Interlocked.Increment(ref AudioPacketsDropped);
                else Send(PcAudioPacket.Rtp(PcAudioPacket.PayloadAudio, seq, ts, ssrc, payload));
                if (block.Count == 4 && block.All(b => b.Length == block[0].Length))
                    foreach (var f in PcAudioPacket.Fec(block.ToArray(), (ushort)(seq - 3), ts - 15, ssrc, seq))
                        Send(f);
                seq++;
                next += 5;
                while (clock.Elapsed.TotalMilliseconds < next) Thread.Sleep(1);
            }
        }

        void Send(byte[] p)
        {
            try { _audio.SendTo(p, _audioPeer!); Interlocked.Increment(ref AudioPacketsSent); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }
    }

    // ---- Control -----------------------------------------------------------------------------------------

    private AesGcm? _aes;
    private uint _hostSeq;

    private void OnControl(byte channel, byte[] data)
    {
        byte[]? plain = data;
        if (ControlEncrypted)
        {
            _aes ??= new AesGcm(_riKey, 16);
            plain = PcControl.Open(_aes, data, fromClient: true);
            if (plain is null) { Inputs.Enqueue("undecryptable"); return; }
        }
        if (PcControl.ParsePlain(plain) is not { } m) return;
        // HDR: say so once the client's control stream is up (Sunshine sends it when the stream starts).
        if (HdrAsked && !_hdrSent) { _hdrSent = true; SendHost(PcControl.HdrMode, [1]); }
        switch (m.Type)
        {
            case PcControl.IdrRequest or PcControl.InvalidateRefFrames:
                Interlocked.Increment(ref KeyframeRequests);
                _keyframeWanted = true;
                break;
            case PcControl.InputData when PcInput.Parse(m.Payload) is { } input:
                OnInput(input.Type, input.Body);
                break;
        }
    }

    private int _lastButtons;

    private void OnInput(uint type, byte[] b)
    {
        switch (type)
        {
            case PcInput.MultiController when PcInput.ParseController(b) is { } c:
                if (c.Buttons != _lastButtons)
                {
                    Inputs.Enqueue($"pad {c.Index} buttons 0x{c.Buttons:X4}");
                    // A pressed: rumble back, so the client's rumble path is exercised too.
                    if ((c.Buttons & PcInput.A) != 0 && (_lastButtons & PcInput.A) == 0) SendHost(PcControl.Rumble, PcControl.RumblePayload(c.Index, 0x8000, 0x4000));
                    _lastButtons = c.Buttons;
                }
                break;
            case PcInput.KeyDown or PcInput.KeyUp:
                Inputs.Enqueue($"key 0x{b[1]:X2} {(type == PcInput.KeyDown ? "down" : "up")}");
                break;
            case PcInput.MouseMoveRel:
                Inputs.Enqueue($"mouse {(short)(b[0] << 8 | b[1])},{(short)(b[2] << 8 | b[3])}");
                break;
            case PcInput.MouseButtonDown or PcInput.MouseButtonUp:
                Inputs.Enqueue($"button {b[0]} {(type == PcInput.MouseButtonDown ? "down" : "up")}");
                break;
            case PcInput.Scroll:
                Inputs.Enqueue($"wheel {(short)(b[0] << 8 | b[1])}");
                break;
            case PcInput.ControllerArrival:
                Inputs.Enqueue($"arrival {b[0]}");
                break;
        }
    }

    private void SendHost(ushort type, byte[] payload)
    {
        var c = _control.Connection;
        if (c is null || !c.Connected) return;
        var plain = PcControl.Plain(type, payload);
        if (ControlEncrypted)
        {
            _aes ??= new AesGcm(_riKey, 16);
            plain = PcControl.Seal(_aes, _hostSeq++, fromClient: false, plain);
        }
        c.SendReliable(0, plain);
    }

    /// <summary>The app was quit (or the host is shutting down): tell the client, stop sending.</summary>
    public void Terminate()
    {
        var code = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(code, 0x80030023);
        SendHost(PcControl.Termination, code);
        _streaming = false;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _streaming = false;
        _http.Stop(); _https.Stop(); _rtsp.Stop();
        _control.Dispose();
        _video.Dispose(); _audio.Dispose();
        _aes?.Dispose();
    }
}
