using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using XStream.Core.Rtp;
using XStream.Core.Video;

namespace XStream.Core.PlayStation.Testing;

/// <summary>
/// Vexel's own pretend vexel-ps, in process, for tests and demos when the real helper isn't built: it speaks the
/// same pipe protocol (docs/PS-HELPER-PROTOCOL.md) and behaves like <c>vexel-ps --fake</c>. Pairing works with PIN
/// 12345678; a stream sends the built-in H.264 test pattern, Opus silence, stats once a second and a rumble each
/// time Cross goes down; Triangle going down sends DualSense effects (<see cref="SendDualSenseDemo"/>); "stop" ends it
/// with a "fake_report". No network at all.
/// </summary>
public sealed class PsFakeHelper
{
    public const string Pin = "12345678";
    public const string RegistKey = "61316232633364340000000000000000"; // "a1b2c3d4", zero-padded
    public const string RpKey = "101112131415161718191a1b1c1d1e1f";

    private readonly Stream _in, _out;
    private readonly object _writeLock = new();
    private CancellationTokenSource? _stream;
    private volatile bool _keyframe;
    private PsButtons _lastButtons;

    /// <summary>Controller states received during the current stream.</summary>
    public ConcurrentQueue<PsControllerState> Pads { get; } = new();
    public int KeyframeRequests;
    public int Rumbles;
    /// <summary>Controller frames that carried motion, microphone packets received while it was on, and whether it's on.</summary>
    public int MotionPads, MicPackets;
    public bool MicOn;
    private bool _haptics;

    // What Triangle sends, the same as vexel-ps --fake (helpers/vexel-ps/src/fake.c): a resistance on the left trigger
    // from zone 3 at strength 5, a full-strength 40 Hz vibration on the right, a pink lightbar, player 2, and 100 ms of
    // a 150 Hz haptics buzz.
    public static readonly byte[] DemoLeft = [0xF8, 0x03, 0x00, 0x48, 0x92, 0x24, 0x00, 0x00, 0x00, 0x00];
    public static readonly byte[] DemoRight = [0xFF, 0x03, 0xFF, 0xFF, 0xFF, 0x3F, 0x00, 0x00, 0x28, 0x00];
    public const byte DemoLeftMode = 0x21, DemoRightMode = 0x26;
    public const int DemoHapticsPackets = 10;
    /// <summary>Drop every Nth video unit (a lossy link: frames_lost goes up). 0: none.</summary>
    public int DropEvery { get; init; }

    private static readonly Lazy<byte[][]> Frames = new(() =>
        H264Packetizer.AccessUnits(TestPattern.Stream(20, 12, 60, 30)).Select(au =>
        {
            var ms = new MemoryStream();
            foreach (var n in au) { ms.Write([0, 0, 0, 1]); ms.Write(n); }
            return ms.ToArray();
        }).ToArray());

    /// <summary>The test pattern as an H.264 file, for <c>vexel-ps --fake --fake-video</c> (written once to the temp folder).</summary>
    public static string PatternFile()
    {
        var f = Path.Combine(Path.GetTempPath(), "vexel-ps-test-pattern-320x192.h264");
        if (!File.Exists(f))
        {
            var tmp = f + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(tmp, TestPattern.Stream(20, 12, 60, 30));
            try { File.Move(tmp, f, overwrite: true); } catch (IOException) { File.Delete(tmp); }
        }
        return f;
    }

    private PsFakeHelper(Stream fromApp, Stream toApp) { _in = fromApp; _out = toApp; }

    /// <summary>A client connected to a new pretend helper.</summary>
    public static PsHelperClient Connect() => Connect(out _);

    public static PsHelperClient Connect(out PsFakeHelper fake, int dropEvery = 0)
    {
        var (clientWrite, helperRead, helperWrite, clientRead, owner) = PsHelperClient.InProcessPipes();
        fake = new PsFakeHelper(helperRead, helperWrite) { DropEvery = dropEvery };
        var f = fake;
        _ = Task.Run(f.Run);
        return new PsHelperClient(clientWrite, clientRead, owned: owner);
    }

    private void Send(string type, params (string, JsonNode?)[] fields) => Write(PsHelperProtocol.ControlFrame(PsHelperProtocol.Message(type, fields)));

    private void Write(byte[] frame)
    {
        lock (_writeLock)
            try { _out.Write(frame); _out.Flush(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private async Task Run()
    {
        Send("ready", ("version", "fake"), ("protocol", PsHelperProtocol.Version), ("chiaki", "none"), ("fake", true));
        try
        {
            while (await PsHelperProtocol.ReadFrameAsync(_in) is var (kind, payload))
            {
                if (kind == PsHelperProtocol.PadKind && PsHelperProtocol.ParsePad(payload) is { } pad) OnPad(pad);
                else if (kind == PsHelperProtocol.Mic && PsHelperProtocol.ParseMic(payload) is { } mic)
                {
                    if (_stream is not null && MicOn && mic.Opus.Length == PsMicEncoder.PacketBytes) Interlocked.Increment(ref MicPackets);
                }
                else if (kind == PsHelperProtocol.Control && JsonNode.Parse(Encoding.UTF8.GetString(payload)) is JsonObject m)
                    if (!Command(m)) break;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException) { }
        _stream?.Cancel();
    }

    private static string? S(JsonObject m, string k) => m[k] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private bool Command(JsonObject m)
    {
        switch (PsHelperClient.TypeOf(m))
        {
            case "register":
                if (S(m, "host") is null || S(m, "account_id") is null) Send("error", ("op", "register"), ("code", "bad_request"), ("message", "register needs host, console, account_id and an 8-digit pin."));
                else if (S(m, "pin") != Pin) Send("error", ("op", "register"), ("code", "failed"), ("message", "The console didn't accept the pairing."));
                else
                {
                    bool ps5 = S(m, "console") != "ps4";
                    Send("registered", ("console", ps5 ? "ps5" : "ps4"), ("target", ps5 ? 1000100 : 1000), ("nickname", ps5 ? "Fake PS5" : "Fake PS4"),
                        ("mac", "020000000005"), ("regist_key", RegistKey), ("rp_key", RpKey), ("rp_key_type", 0));
                }
                break;
            case "wake":
                Send("woken");
                break;
            case "stream":
                _stream?.Cancel();
                Send("connecting");
                if (S(m, "host") is null || S(m, "regist_key") != RegistKey || S(m, "rp_key") != RpKey)
                {
                    Send("quit", ("reason", "refused"), ("error", true), ("message", "The console refused the session"));
                    break;
                }
                int fps = (int?)m["fps"] is int f and > 0 and <= 240 ? f : 60;
                Send("connected", ("width", 320), ("height", 192), ("fps", fps), ("bitrate_kbps", (int?)m["bitrate_kbps"] ?? 15000), ("codec", "h264"));
                Send("audio_format", ("codec", "opus"), ("channels", 2), ("rate", 48000), ("frame_size", 960));
                Pads.Clear(); KeyframeRequests = 0; Rumbles = 0; _lastButtons = PsButtons.None;
                MotionPads = 0; MicPackets = 0; MicOn = false; _haptics = m["haptics"] is JsonValue hv && hv.TryGetValue(out bool hw) && hw;
                var cts = _stream = new CancellationTokenSource();
                new Thread(() => Stream(fps, cts.Token)) { IsBackground = true, Name = "vexel-fake-ps" }.Start();
                break;
            case "keyframe":
                Interlocked.Increment(ref KeyframeRequests);
                _keyframe = true;
                break;
            case "standby":
                if (_stream is { } s) { s.Cancel(); _stream = null; Send("quit", ("reason", "shutdown"), ("error", false), ("message", "The console went to rest mode")); }
                break;
            case "stop":
                if (_stream is { } st)
                {
                    st.Cancel(); _stream = null;
                    Send("quit", ("reason", "stopped"), ("error", false), ("message", "Stopped"));
                    Send("fake_report", ("pads", Pads.Count), ("last_buttons", (uint)_lastButtons), ("keyframe_requests", KeyframeRequests), ("rumbles", Rumbles),
                        ("motion_pads", MotionPads), ("mic_packets", MicPackets), ("mic_on", MicOn));
                }
                break;
            case "exit":
                return false;
            case "mic":
                if (_stream is not null) MicOn = m["on"] is JsonValue mv && mv.TryGetValue(out bool on) && on;
                break;
            case "cancel" or "login_pin":
                break;
            default:
                Send("error", ("op", PsHelperClient.TypeOf(m)), ("code", "unknown_command"), ("message", "vexel-ps doesn't know that command."));
                break;
        }
        return true;
    }

    private void OnPad(PsControllerState p)
    {
        if (_stream is null) return;
        bool crossDown = p.Buttons.HasFlag(PsButtons.Cross) && !_lastButtons.HasFlag(PsButtons.Cross);
        bool triangleDown = p.Buttons.HasFlag(PsButtons.Triangle) && !_lastButtons.HasFlag(PsButtons.Triangle);
        _lastButtons = p.Buttons;
        if (p.Motion.Has) Interlocked.Increment(ref MotionPads);
        Pads.Enqueue(p);
        if (crossDown) { Interlocked.Increment(ref Rumbles); Send("rumble", ("left", 200), ("right", 100)); }
        if (triangleDown) SendDualSenseDemo();
    }

    /// <summary>What a PS5 game's DualSense effects look like on the pipe (Triangle going down sends them).</summary>
    private void SendDualSenseDemo()
    {
        Send("trigger_effects", ("type_left", DemoLeftMode), ("type_right", DemoRightMode),
            ("left", new JsonArray(DemoLeft.Select(b => (JsonNode)(int)b).ToArray())), ("right", new JsonArray(DemoRight.Select(b => (JsonNode)(int)b).ToArray())));
        Send("led", ("r", 255), ("g", 0), ("b", 64));
        Send("player_index", ("index", 1));
        if (!_haptics) return;
        for (int k = 0; k < DemoHapticsPackets; k++)
            Write(PsHelperProtocol.Frame(PsHelperProtocol.Haptics, PsHelperProtocol.HapticsPayload(new PsHapticsPacket((ulong)k * 10_000, (uint)k, DemoHaptics(k)))));
    }

    /// <summary>One 10 ms haptics packet of the demo buzz: 30 stereo frames at 3 kHz, 150 Hz, both actuators.</summary>
    public static byte[] DemoHaptics(int packet)
    {
        var b = new byte[120];
        for (int i = 0; i < 30; i++)
        {
            short v = (short)Math.Round(12000 * Math.Sin(2 * Math.PI * 150 * (packet * 30 + i) / 3000.0));
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 4), v);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(i * 4 + 2), v);
        }
        return b;
    }

    private void Stream(int fps, CancellationToken ct)
    {
        var frames = Frames.Value;
        var clock = Stopwatch.StartNew();
        long nextVideo = 0, nextAudio = 0, nextStats = 1_000_000;
        uint seq = 0, aseq = 0; int idx = 0, window = 0, lost = 0;
        while (!ct.IsCancellationRequested)
        {
            long now = clock.Elapsed.Ticks / 10;
            if (now >= nextVideo)
            {
                if (_keyframe) { _keyframe = false; while (idx > 0 && !IsKey(frames[idx])) idx--; }
                var data = frames[idx];
                idx = (idx + 1) % frames.Length;
                if (DropEvery > 0 && seq % DropEvery == DropEvery - 1) { seq++; lost++; }
                else
                {
                    Write(PsHelperProtocol.Frame(PsHelperProtocol.Video, PsHelperProtocol.VideoPayload(new PsVideoUnit((ulong)now, seq++, IsKey(data), false, false, lost, data))));
                    lost = 0;
                }
                window++;
                nextVideo += 1_000_000 / fps;
            }
            if (now >= nextAudio)
            {
                Write(PsHelperProtocol.Frame(PsHelperProtocol.Audio, PsHelperProtocol.AudioPayload(new PsAudioPacket((ulong)now, aseq++, [0xFC]))));
                nextAudio += 20_000;
            }
            if (now >= nextStats)
            {
                Send("stats", ("bitrate_mbps", 1.5), ("packet_loss", 0), ("frames", window), ("frames_lost", 0), ("rtt_ms", 1));
                window = 0;
                nextStats += 1_000_000;
            }
            long wait = Math.Min(nextVideo, nextAudio) - clock.Elapsed.Ticks / 10;
            if (wait > 1000) ct.WaitHandle.WaitOne(TimeSpan.FromTicks(wait * 10));
        }
    }

    private static bool IsKey(byte[] au)
    {
        for (int i = 0; i + 4 < au.Length; i++)
            if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] & 0x1F) is 5 or 7) return true;
        return false;
    }
}
