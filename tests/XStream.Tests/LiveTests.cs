using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XStream.Core.Live;
using XStream.Core.Video;

/// <summary>Go live: FLV tags, AMF0, RTMP chunking, the handshake and publish against a fake server, timestamps.</summary>
static class LiveTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what} expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }
    private static void Bytes(byte[] expected, ReadOnlySpan<byte> actual, string what)
    {
        if (!actual.SequenceEqual(expected)) throw new Exception($"{what}: expected {Convert.ToHexString(expected)}, got {Convert.ToHexString(actual)}");
    }

    // A real-looking SPS/PPS (High, level 4.2) and a slice, as the console sends them: AUD, SPS, PPS, IDR.
    private static readonly byte[] Sps = [0x67, 0x64, 0x00, 0x2A, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0x84];
    private static readonly byte[] Pps = [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];
    private static readonly byte[] Idr = [0x65, 0x88, 0x84, 0x00, 0x33, 0xFF];
    private static byte[] KeyAu() => [0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, .. Sps, 0, 0, 0, 1, .. Pps, 0, 0, 1, .. Idr];

    public static IEnumerable<(string, Action)> All =>
    [
        ("FLV: AVC sequence header is the decoder configuration record", () =>
        {
            var h = Flv.AvcSequenceHeader(Sps, Pps);
            Bytes([0x17, 0x00, 0, 0, 0, 0x01, 0x64, 0x00, 0x2A, 0xFF, 0xE1, 0x00, (byte)Sps.Length, .. Sps, 0x01, 0x00, (byte)Pps.Length, .. Pps], h, "sequence header");
        }),
        ("FLV: a frame is length-prefixed NAL units without AUD, SPS or PPS", () =>
        {
            var (sps, pps) = Flv.ParameterSets(KeyAu());
            Bytes(Sps, sps, "SPS found"); Bytes(Pps, pps, "PPS found");
            var key = Flv.AvcFrame(KeyAu(), true)!;
            Bytes([0x17, 0x01, 0, 0, 0, 0, 0, 0, (byte)Idr.Length, .. Idr], key, "key frame");
            var inter = Flv.AvcFrame([0, 0, 0, 1, 0x41, 0x9A, 0x02], false)!;
            Bytes([0x27, 0x01, 0, 0, 0, 0, 0, 0, 3, 0x41, 0x9A, 0x02], inter, "inter frame");
            True(Flv.AvcFrame([0, 0, 0, 1, 0x09, 0xF0], false) is null, "only a delimiter: nothing to send");
        }),
        ("FLV: AAC-LC 48 kHz stereo config and audio tags", () =>
        {
            Bytes([0x11, 0x90], Flv.AacConfig(), "AudioSpecificConfig");
            Bytes([0xAF, 0x00, 0x11, 0x90], Flv.AacSequenceHeader(Flv.AacConfig()), "AAC sequence header");
            Bytes([0xAF, 0x01, 0x21, 0x10], Flv.AacFrame([0x21, 0x10]), "AAC frame");
        }),
        ("FLV: file tags carry the timestamp's top byte last and their own size after", () =>
        {
            var t = Flv.Tag(Flv.VideoType, 0x12345678, [0xAA, 0xBB]);
            Bytes([9, 0, 0, 2, 0x34, 0x56, 0x78, 0x12, 0, 0, 0, 0xAA, 0xBB, 0, 0, 0, 13], t, "tag");
            Bytes([(byte)'F', (byte)'L', (byte)'V', 1, 5, 0, 0, 0, 9, 0, 0, 0, 0], Flv.FileHeader(true, true), "file header");
        }),
        ("AMF0: connect command bytes and a round trip", () =>
        {
            var b = Amf0.Encode("connect", 1.0, new List<(string, object?)> { ("app", "live"), ("ok", true) }, null);
            Bytes([2, 0, 7, .. "connect"u8, 0, 0x3F, 0xF0, 0, 0, 0, 0, 0, 0, 3, 0, 3, .. "app"u8, 2, 0, 4, .. "live"u8, 0, 2, .. "ok"u8, 1, 1, 0, 0, 9, 5], b, "connect");
            var v = Amf0.Decode(b);
            Eq(4, v.Count); Eq("connect", (string)v[0]!); Eq(1.0, (double)v[1]!);
            var o = (Dictionary<string, object?>)v[2]!;
            Eq("live", (string)o["app"]!); Eq(true, (bool)o["ok"]!); True(v[3] is null, "null");
        }),
        ("AMF0: reads an ECMA array (FFmpeg and nginx send onStatus info this way)", () =>
        {
            byte[] b = [8, 0, 0, 0, 1, 0, 4, .. "code"u8, 2, 0, 3, .. "abc"u8, 0, 0, 9];
            var v = Amf0.Decode(b);
            Eq("abc", (string)((Dictionary<string, object?>)v[0]!)["code"]!);
        }),
        ("RTMP URL: app, port defaults and tcUrl", () =>
        {
            var t = RtmpUrl.Parse("rtmps://ingest.global-contribute.live-video.net/app")!;
            True(t.Secure, "rtmps"); Eq(443, t.Port); Eq("app", t.App);
            var y = RtmpUrl.Parse("rtmp://a.rtmp.youtube.com/live2/")!;
            Eq(1935, y.Port); Eq("live2", y.App); Eq("rtmp://a.rtmp.youtube.com:1935/live2", y.TcUrl);
            Eq("live/sub", RtmpUrl.Parse("rtmp://127.0.0.1:1936/live/sub")!.App);
            True(RtmpUrl.Parse("http://example.com/app") is null, "not RTMP");
            True(RtmpUrl.Parse("rtmp://example.com") is null, "no app");
        }),
        ("Go live services: addresses and the bitrate cap", () =>
        {
            Eq("ingest.global-contribute.live-video.net", LiveServices.Resolve(LiveService.Twitch, null).Url!.Host);
            True(LiveServices.Resolve(LiveService.Custom, "").Url is null, "custom needs an address");
            True(LiveServices.Resolve(LiveService.Custom, "srt://x").Problem.Contains("rtmp://"), "says what's wrong");
            Eq(6.0, LiveServices.CapMbps(LiveService.Twitch, true, 0)); Eq(8.0, LiveServices.CapMbps(LiveService.Twitch, true, 8));
            Eq((double?)null, LiveServices.CapMbps(LiveService.Twitch, false, 0)); Eq((double?)null, LiveServices.CapMbps(LiveService.Custom, true, 0));
        }),
        ("RTMP chunks: a type 0 header, then type 3 continuations at the chunk size", () =>
        {
            var payload = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
            byte[] buf = [];
            int n = RtmpChunkWriter.Encode(6, new RtmpMessage(9, 1, 0x010203, payload), 128, ref buf);
            Eq(1 + 11 + 300 + 2, n, "size");
            Bytes([0x06, 0x01, 0x02, 0x03, 0x00, 0x01, 0x2C, 0x09, 0x01, 0, 0, 0], buf.AsSpan(0, 12), "first header");
            Eq((byte)0xC6, buf[12 + 128], "continuation"); Eq((byte)0xC6, buf[12 + 128 + 1 + 128], "second continuation");
            Bytes(payload[128..256], buf.AsSpan(12 + 129, 128), "second chunk body");
        }),
        ("RTMP chunks: extended timestamps repeat on continuations; big chunk stream ids", () =>
        {
            byte[] buf = [];
            int n = RtmpChunkWriter.Encode(70, new RtmpMessage(8, 1, 0x01000000, new byte[200]), 128, ref buf);
            Eq(2 + 11 + 4 + 2 + 4 + 200, n, "size");
            Bytes([0x00, 70 - 64, 0xFF, 0xFF, 0xFF], buf.AsSpan(0, 5), "2-byte basic header, marker");
            Bytes([0x01, 0, 0, 0], buf.AsSpan(13, 4), "extended timestamp");
            Bytes([0xC0, 70 - 64, 0x01, 0, 0, 0], buf.AsSpan(17 + 128, 6), "continuation repeats it");
            n = RtmpChunkWriter.Encode(400, new RtmpMessage(8, 1, 5, [1]), 128, ref buf);
            Bytes([0x01, (400 - 64) & 0xFF, (400 - 64) >> 8], buf.AsSpan(0, 3), "3-byte basic header");
        }),
        ("RTMP chunks: the reader puts messages back together from every header type", () =>
        {
            var ms = new MemoryStream();
            var w = new RtmpChunkWriter(ms);
            w.Write(6, new RtmpMessage(9, 1, 100, Enumerable.Range(0, 500).Select(i => (byte)i).ToArray()));
            w.Write(3, new RtmpMessage(20, 0, 0x1234567, [1, 2, 3])); // extended timestamp
            // Hand-made: type 1 (delta 20, new length/type), type 2 (delta 5), type 3 (same again) on chunk stream 6.
            ms.Write([0x46, 0, 0, 20, 0, 0, 2, 8, 0xAA, 0xBB]);
            ms.Write([0x86, 0, 0, 5, 0xCC, 0xDD]);
            ms.Write([0xC6, 0xEE, 0xFF]);
            // The server raises its chunk size: the next message comes in one chunk.
            var big = new RtmpChunkWriter(ms);
            big.SetChunkSize(4096);
            big.Write(5, new RtmpMessage(18, 1, 7, new byte[3000]));
            ms.Position = 0;
            var r = new RtmpChunkReader(ms);
            RtmpMessage Next() => r.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            var a = Next(); Eq(500, a.Payload.Length); Eq(100u, a.Timestamp); Eq((byte)99, a.Payload[99]); Eq(1u, a.StreamId);
            var b = Next(); Eq(0x1234567u, b.Timestamp); Eq(3, b.Payload.Length);
            var c = Next(); Eq(120u, c.Timestamp); Eq((byte)8, c.Type); Eq(1u, c.StreamId);
            var d = Next(); Eq(125u, d.Timestamp); Bytes([0xCC, 0xDD], d.Payload, "type 2 keeps the length");
            var e = Next(); Eq(130u, e.Timestamp); Bytes([0xEE, 0xFF], e.Payload, "type 3 reuses the delta");
            Eq((byte)1, Next().Type); Eq(4096, r.ChunkSize);
            Eq(3000, Next().Payload.Length);
        }),
        ("RTMP: handshake, connect, createStream and publish against a fake server", () =>
        {
            using var server = new FakeRtmpServer();
            var pub = RtmpPublisher.ConnectAsync(RtmpUrl.Parse($"rtmp://127.0.0.1:{server.Port}/live")!, "secret-key").GetAwaiter().GetResult();
            pub.SendMetadata(Flv.Metadata(1920, 1080, 60, 6000, true));
            pub.SendVideo(Flv.AvcSequenceHeader(Sps, Pps), 0);
            pub.SendVideo(Flv.AvcFrame(KeyAu(), true)!, 0);
            pub.SendAudio(Flv.AacSequenceHeader(Flv.AacConfig()), 0);
            pub.SendVideo(new byte[20_000], 17); // several chunks
            server.WaitFor(m => m.Type == 9 && m.Timestamp == 17);
            pub.DisposeAsync().AsTask().Wait();
            Eq("live", server.App); Eq("secret-key", server.PublishedKey);
            True(server.TcUrl.StartsWith("rtmp://127.0.0.1:"), "tcUrl " + server.TcUrl);
            True(server.PongSeen, "answered the ping");
            True(server.AcksSeen > 0, "acknowledged the server's bytes");
            var media = server.Media;
            Eq((byte)18, media[0].Type, "metadata first");
            True(Amf0.Decode(media[0].Payload) is [ "@setDataFrame", "onMetaData", Dictionary<string, object?> meta ] && (double)meta["width"]! == 1920, "metadata");
            Bytes(Flv.AvcSequenceHeader(Sps, Pps), media[1].Payload, "sequence header arrives whole");
            Eq(20_000, media[4].Payload.Length, "big frame arrives whole");
            True(media.All(m => m.StreamId == 1), "on the created stream");
        }),
        ("RTMP: a server that hangs up after publish means a wrong stream key", () =>
        {
            using var server = new FakeRtmpServer { HangUpOnPublish = true };
            try
            {
                RtmpPublisher.ConnectAsync(RtmpUrl.Parse($"rtmp://127.0.0.1:{server.Port}/app")!, "bad").GetAwaiter().GetResult();
                throw new Exception("expected a refusal");
            }
            catch (RtmpException e) { True(e.KeyProblem, "key problem"); True(e.Message.Contains("stream key"), e.Message); True(!e.Message.Contains("bad"), "the key isn't in the message"); }
        }),
        ("RTMP: an error status on publish is refused with a plain reason", () =>
        {
            using var server = new FakeRtmpServer { PublishStatus = ("error", "NetStream.Publish.BadName") };
            try { RtmpPublisher.ConnectAsync(RtmpUrl.Parse($"rtmp://127.0.0.1:{server.Port}/app")!, "k").GetAwaiter().GetResult(); throw new Exception("expected a refusal"); }
            catch (RtmpException e) { True(e.KeyProblem, "key problem"); Eq("The server didn't accept the stream key", e.Message); }
        }),
        ("RTMPS: publishes over TLS (self-signed test certificate)", () =>
        {
            using var server = new FakeRtmpServer(tls: true);
            var opts = new RtmpOptions { CertificateCheck = (_, _, _, _) => true };
            var pub = RtmpPublisher.ConnectAsync(RtmpUrl.Parse($"rtmps://127.0.0.1:{server.Port}/app")!, "k", opts).GetAwaiter().GetResult();
            pub.SendVideo(Flv.AvcSequenceHeader(Sps, Pps), 0);
            server.WaitFor(m => m.Type == 9);
            pub.DisposeAsync().AsTask().Wait();
            Eq("k", server.PublishedKey);
        }),
        ("Live timeline: video runs on RTP time across the 32-bit wrap", () =>
        {
            var t = new LiveTimeline();
            uint start = uint.MaxValue - 3000;
            Eq(0.0, t.Video(start, 5000));
            double ms = 0;
            for (int i = 1; i <= 120; i++) ms = t.Video(start + (uint)(i * 1500), 5000 + i * 16.67 + (i % 3) * 4); // jittery arrivals
            True(Math.Abs(ms - 2000) < 0.01, $"RTP time, not arrival jitter ({ms})");
            Eq(0, t.Resyncs);
        }),
        ("Live timeline: a jump in the RTP clock (reconnect) starts again from arrival time, never backwards", () =>
        {
            var t = new LiveTimeline();
            t.Video(1000, 0);
            t.Video(1000 + 90 * 5000, 5000);
            double after = t.Video(77, 5100); // clock restarted
            True(Math.Abs(after - 5100) < 0.01, $"from arrival ({after})");
            Eq(1, t.Resyncs);
            True(t.Video(77 + 90 * 100, 5200) - after is > 99 and < 101, "then RTP time again");
            // A small step back (well within the jump allowance) is held, not sent backwards.
            True(t.Video(77, 5210) >= after + 100, "never backwards");
        }),
        ("Live timeline: audio is dropped before the first keyframe, then counted in samples", () =>
        {
            var t = new LiveTimeline();
            True(!t.Audio(960, 10), "before video");
            t.Video(0, 1000);
            for (int i = 1; i <= 50; i++) True(t.Audio(960, 1000 + i * 20 + (i % 2) * 7), "after"); // 1 s, jittery
            Eq(7.0, t.SampleMs(0));     // the first packet arrived 27 ms in, holding 20 ms of sound
            Eq(507.0, t.SampleMs(24_000));
            // A second's gap in the sound: picks up from when it arrives.
            t.Audio(960, 1000 + 2600);
            Eq(1, t.Resyncs);
            True(Math.Abs(t.SampleMs(48_000) - 2580) < 0.01, $"resynced ({t.SampleMs(48_000)})");
        }),
        ("AAC encoder: 1 s of sound becomes ~47 frames (macOS AudioToolbox or FFmpeg)", () =>
        {
            using var enc = IAacEncoder.Create(160, out var why);
            if (enc is null) { Console.WriteLine("        (skipped: " + why + ")"); return; }
            var pcm = new short[48_000 * 2];
            for (int i = 0; i < 48_000; i++) pcm[2 * i] = pcm[2 * i + 1] = (short)(Math.Sin(i * 2 * Math.PI * 440 / 48000) * 8000);
            var frames = new List<byte[]>();
            for (int i = 0; i < 50; i++) enc.Encode(pcm.AsSpan(i * 1920, 1920), frames);
            True(frames.Count is >= 42 and <= 47, $"{frames.Count} frames");
            True(frames.All(f => f.Length is > 0 and < 1600), "plausible frame sizes");
            True(enc.PrimingSamples is >= 1024 and <= 2112, "priming " + enc.PrimingSamples);
        }),
        ("Stream menu: Go live on the Stream tab, with the broadcast's status", () =>
        {
            static XStream.Core.Xbox.GamepadState[] Pad(XStream.Core.Xbox.GamepadButtons b) => [new(0, b, 0, 0, 0, 0, 0, 0)];
            var ov = new XStream.Player.StreamOverlay("Xbox", new XStream.Core.Config.AppSettings(), false, consoleControl: true);
            void Press(XStream.Core.Xbox.GamepadButtons b) { ov.OnPad(Pad(b)); ov.OnPad(Pad(XStream.Core.Xbox.GamepadButtons.None)); }
            int toggled = 0;
            ov.GoLiveToggled += () => toggled++;
            ov.OnKey(27);
            Press(XStream.Core.Xbox.GamepadButtons.LeftShoulder); Eq("Stream", ov.MenuTab);
            for (int i = 0; i < 3; i++) Press(XStream.Core.Xbox.GamepadButtons.DPadDown);
            Eq("Go live", ov.MenuSelection);
            Eq("Go live: Off", ov.LiveMenuText);
            Press(XStream.Core.Xbox.GamepadButtons.A);
            Eq(1, toggled, "chosen");
            ov.SetLive(new LiveStatus { State = LiveState.Connecting });
            Eq("Stop live: Connecting…", ov.LiveMenuText); Eq("Stop live", ov.MenuSelection);
            ov.SetLive(new LiveStatus { State = LiveState.Live, Elapsed = TimeSpan.FromSeconds(4954), Mbps = 5.84 });
            Eq("Stop live: Live 1:22:34 · 5.8 Mbps", ov.LiveMenuText);
            True(ov.Visible, "the LIVE pill shows over the game");
            ov.SetLive(new LiveStatus { State = LiveState.Failed, Problem = "The server didn't accept the stream key" });
            Eq("Go live: The server didn't accept the stream key", ov.LiveMenuText);
        }),
        ("Go live: the stream key is kept in its own file, readable only by you", () =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"vexel-key-{Guid.NewGuid():N}");
            try
            {
                StreamKeyStore.Save("  live_123_abc \n", path);
                Eq("live_123_abc", StreamKeyStore.Load(path));
                if (!OperatingSystem.IsWindows()) Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
                StreamKeyStore.Save("", path);
                True(!File.Exists(path), "an empty key removes the file");
            }
            finally { File.Delete(path); }
        }),
        ("Go live: the broadcaster starts on a keyframe, asks for keyframes, and reconnects after a drop", () =>
        {
            using var server = new FakeRtmpServer();
            var stream = TestPattern.Stream(4, 3, 240, 60);
            var aus = XStream.Core.Rtp.H264Packetizer.AccessUnits(stream)
                .Select(au => (data: au.SelectMany(n => (byte[])[0, 0, 0, 1, .. n]).ToArray(), key: au.Any(n => (n[0] & 0x1F) == 5))).ToList();
            int asks = 0;
            using var live = new LiveBroadcast(new LiveOptions
            {
                Url = RtmpUrl.Parse($"rtmp://127.0.0.1:{server.Port}/live")!, StreamKey = "k",
                KeyframeNeeded = () => Interlocked.Increment(ref asks), RetryMs = [50],
            });
            var states = new List<LiveState>();
            live.Changed += s => { lock (states) states.Add(s.State); };
            var deadline = DateTime.UtcNow.AddSeconds(10);
            void Feed(int from, int count)
            {
                for (int i = from; i < from + count; i++) { live.OnVideo(aus[i % aus.Count].data, aus[i % aus.Count].key, (uint)(i * 1500)); Thread.Sleep(2); }
            }
            while (server.Publishes < 1 && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Thread.Sleep(200);
            Feed(1, 10); // inter frames: nothing goes out until a keyframe
            True(server.Media.Count == 0, "waits for a keyframe");
            Feed(0, 30);
            server.WaitFor(m => m.Type == 9 && m.Timestamp > 0);
            var first = server.Media.First(m => m.Type == 9);
            Eq((byte)0, first.Payload[1], "sequence header first"); Eq((byte)0x17, server.Media.Where(m => m.Type == 9).ElementAt(1).Payload[0], "then the keyframe");
            Eq(0u, server.Media.Where(m => m.Type == 9).ElementAt(1).Timestamp, "at time 0");
            True(asks >= 1, "asked for a keyframe");
            server.DropClients();
            deadline = DateTime.UtcNow.AddSeconds(10);
            while (server.Publishes < 2 && DateTime.UtcNow < deadline) Feed(0, 5);
            Eq(2, server.Publishes, "published again");
            lock (states) True(states.Contains(LiveState.Reconnecting), "said it was reconnecting");
        }),
    ];
}

/// <summary>
/// A tiny RTMP server for the tests: the handshake, then _result for connect and createStream and onStatus for publish,
/// recording what the publisher sends. It pings the client and asks for acknowledgements every 100 bytes.
/// </summary>
sealed class FakeRtmpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2? _cert;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<RtmpMessage> _media = [];
    private readonly List<TcpClient> _clients = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string App { get; private set; } = "";
    public string TcUrl { get; private set; } = "";
    public string PublishedKey { get; private set; } = "";
    public bool PongSeen { get; private set; }
    public int AcksSeen { get; private set; }
    public int Publishes { get; private set; }
    public bool HangUpOnPublish { get; init; }
    public (string level, string code) PublishStatus { get; init; } = ("status", "NetStream.Publish.Start");
    public List<RtmpMessage> Media { get { lock (_media) return [.. _media]; } }

    public FakeRtmpServer(bool tls = false)
    {
        if (tls)
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _cert = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, "t"), "t");
        }
        _listener.Start();
        _ = Task.Run(Accept);
    }

    public void WaitFor(Func<RtmpMessage, bool> match, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until) { if (Media.Any(match)) return; Thread.Sleep(10); }
        throw new Exception("the server never got the expected message");
    }

    public void DropClients() { lock (_clients) { foreach (var c in _clients) c.Close(); _clients.Clear(); } lock (_media) _media.Clear(); }

    private async Task Accept()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            lock (_clients) _clients.Add(c);
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient client)
    {
        try
        {
            Stream s = client.GetStream();
            if (_cert is not null)
            {
                var tls = new SslStream(s);
                await tls.AuthenticateAsServerAsync(_cert);
                s = tls;
            }
            var c0c1 = new byte[1537];
            await s.ReadExactlyAsync(c0c1);
            if (c0c1[0] != 3) throw new Exception("bad C0");
            var s1 = new byte[1536]; RandomNumberGenerator.Fill(s1.AsSpan(8));
            await s.WriteAsync((byte[])[3, .. s1, .. c0c1.AsSpan(1)]); // S0, S1, S2 (echo of C1)
            var c2 = new byte[1536];
            await s.ReadExactlyAsync(c2);
            if (!c2.AsSpan(8).SequenceEqual(s1.AsSpan(8))) throw new Exception("C2 doesn't echo S1");
            var r = new RtmpChunkReader(s);
            var w = new RtmpChunkWriter(s);
            var gate = new object();
            void Send(int csid, RtmpMessage m) { lock (gate) { w.Write(csid, m); s.Flush(); } }
            byte[] Be32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }
            Send(2, new RtmpMessage(RtmpMessage.WindowAckSize, 0, 0, Be32(100)));
            Send(2, new RtmpMessage(RtmpMessage.SetPeerBandwidth, 0, 0, [.. Be32(1000), 2]));
            Send(2, new RtmpMessage(RtmpMessage.UserControl, 0, 0, [0, 6, 0, 0, 0x12, 0x34]));
            while (!_cts.IsCancellationRequested)
            {
                var m = await r.ReadAsync(_cts.Token);
                switch (m.Type)
                {
                    case RtmpMessage.UserControl when m.Payload is [0, 7, 0, 0, 0x12, 0x34]: PongSeen = true; break;
                    case RtmpMessage.Acknowledgement: AcksSeen++; break;
                    case RtmpMessage.CommandAmf0:
                        var v = Amf0.Decode(m.Payload);
                        string name = v[0] as string ?? "";
                        double txn = v.Count > 1 && v[1] is double t ? t : 0;
                        if (name == "connect" && v[2] is Dictionary<string, object?> o)
                        {
                            App = o["app"] as string ?? ""; TcUrl = o["tcUrl"] as string ?? "";
                            Send(3, new RtmpMessage(20, 0, 0, Amf0.Encode("onBWDone", 0.0, null))); // noise a real server sends
                            Send(3, new RtmpMessage(20, 0, 0, Amf0.Encode("_result", txn, new List<(string, object?)> { ("fmsVer", "FMS/3,0,1,123") },
                                new List<(string, object?)> { ("level", "status"), ("code", "NetConnection.Connect.Success") })));
                        }
                        else if (name == "createStream") Send(3, new RtmpMessage(20, 0, 0, Amf0.Encode("_result", txn, null, 1.0)));
                        else if (name == "publish")
                        {
                            PublishedKey = v[3] as string ?? "";
                            if (HangUpOnPublish) { client.Close(); return; }
                            Publishes++;
                            Send(5, new RtmpMessage(20, 1, 0, Amf0.Encode("onStatus", 0.0, null,
                                new List<(string, object?)> { ("level", PublishStatus.level), ("code", PublishStatus.code), ("description", "test") })));
                        }
                        break;
                    case RtmpMessage.Audio or RtmpMessage.Video or RtmpMessage.DataAmf0:
                        lock (_media) _media.Add(m);
                        break;
                }
            }
        }
        catch { client.Close(); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        DropClients();
        _cert?.Dispose();
    }
}
