using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;

namespace XStream.Core.PlayStation;

public sealed record PsStreamOptions
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int Fps { get; init; } = 60;
    public int Kbps { get; init; } = 15_000;
    /// <summary>"h264" (what Vexel's decoders take), "hevc" or "hevc_hdr" (PS5 only).</summary>
    public string Codec { get; init; } = "h264";
    /// <summary>The PSN account ID (base64), when known: some consoles want it with the session.</summary>
    public string? AccountId { get; init; }
    /// <summary>Ask the helper for the console's haptics (protocol 2): PCM for a DualSense's actuators, or to make rumble from.</summary>
    public bool Haptics { get; init; }
}

/// <summary>Numbers for the stats line and the stream menu.</summary>
public readonly record struct PsStreamStats(long Frames, long FramesRecovered, long FramesLost, long AudioPackets, double Kbps, double LossPct, double RttMs);

/// <summary>
/// A Remote Play stream from a paired console, through the helper: Vexel sends "stream" with the pairing keys and
/// what picture it wants; the helper sends back H.264 access units and Opus packets (which Vexel decodes as it does
/// an Xbox stream), rumble, stats and why it ended. Controller states, keyframe requests and rest mode go the
/// other way. Events are raised on the helper's reader task and must be quick.
/// </summary>
public sealed class PsStream : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private PsHelperClient? _helper;
    private readonly object _gate = new();
    private bool _ended, _connected;
    private double _lastKeyRequest = -1e9;
    private long _frames, _recovered, _lost, _audio, _bytes;
    private double _statsAt;
    private long _statsBytes;
    private double _helperLoss, _helperRtt;

    /// <summary>An H.264 (Annex-B) access unit: data, a 90 kHz timestamp, whether it's a keyframe.</summary>
    public event Action<byte[], uint, bool>? Frame;
    /// <summary>An Opus packet and its sequence number.</summary>
    public event Action<byte[], int>? Audio;
    /// <summary>Rumble from the game: low and high frequency motors, 0..1.</summary>
    public event Action<float, float>? Rumble;
    /// <summary>The game's adaptive trigger effects (left, right), as the console sent them.</summary>
    public event Action<Input.TriggerEffect, Input.TriggerEffect>? TriggerEffects;
    /// <summary>The lightbar colour the game asked for.</summary>
    public event Action<byte, byte, byte>? Led;
    /// <summary>Which player this controller is (0 = player 1).</summary>
    public event Action<int>? PlayerIndex;
    /// <summary>A haptics packet: 3 kHz stereo s16le PCM, 10 ms (only when <see cref="PsStreamOptions.Haptics"/>).</summary>
    public event Action<byte[]>? Haptics;
    /// <summary>The console's DualSense intensity settings changed: haptics, triggers (0 off, 1 strong, 2 medium, 3 weak; null = not said).</summary>
    public event Action<int?, int?>? Intensity;
    public event Action<string>? Log;
    /// <summary>The stream ended: why, in words, and whether it was a failure (lost or refused) rather than a goodbye.</summary>
    public event Action<string, bool>? Ended;

    /// <summary>The helper's "connected" (the picture the console agreed to send), once it's up.</summary>
    public JsonObject? Info { get; private set; }
    public double NowMs => _clock.Elapsed.TotalMilliseconds;

    /// <summary>
    /// Start the helper (<paramref name="helper"/> for a pretend one), ask for the stream and wait until the console
    /// says yes. Throws <see cref="PsException"/> with a reason people can act on.
    /// </summary>
    public async Task ConnectAsync(IPAddress address, PsRegisteredConsole console, PsStreamOptions o, Func<PsHelperClient>? helper = null, CancellationToken ct = default)
    {
        var c = _helper = helper?.Invoke() ?? PsHelperClient.Start();
        c.Log += m => Log?.Invoke(m);
        c.Message += OnMessage;
        c.Video += OnVideo;
        c.Audio += a => { Interlocked.Increment(ref _audio); Interlocked.Add(ref _bytes, a.Data.Length); Audio?.Invoke(a.Data, (int)a.Seq); };
        c.Haptics += h => { Interlocked.Increment(ref _haptics); Haptics?.Invoke(h.Pcm); };
        c.Closed += why => { if (why is not null) End(why, failed: true); };
        var ready = await c.WaitReadyAsync(ct).ConfigureAwait(false);
        if (ready["fake"] is JsonValue fv && fv.TryGetValue(out bool fake) && fake) Log?.Invoke("vexel-ps is pretending to be a console (testing)");

        var up = c.WaitFor(m => PsHelperClient.TypeOf(m) is "connected" or "quit" || PsRegistration.IsError(m, "stream"), TimeSpan.FromSeconds(40),
            "The console didn't answer. Check it's on (or in rest mode) and on this network, with Remote Play turned on.", ct);
        c.Send("stream", ("host", address.ToString()), ("console", PsHelperProtocol.ConsoleField(console.Kind)),
            ("regist_key", console.RegistKey), ("rp_key", console.RpKey), ("account_id", o.AccountId is { } a ? PsHelperProtocol.AccountField(a) : null),
            ("width", o.Width), ("height", o.Height), ("fps", o.Fps), ("bitrate_kbps", o.Kbps), ("codec", o.Codec), ("dualsense", true),
            ("haptics", o.Haptics ? true : null));
        var m = await up.ConfigureAwait(false);
        switch (PsHelperClient.TypeOf(m))
        {
            case "connected":
                Info = m;
                lock (_gate) _connected = true;
                Log?.Invoke($"Stream: {m["width"]}x{m["height"]} at {m["fps"]} fps, {m["codec"]}, {m["bitrate_kbps"]} kb/s");
                return;
            case "quit":
                lock (_gate) _ended = true;
                throw new PsException(QuitMessage(m, console.Name).text);
            default:
                lock (_gate) _ended = true;
                throw new PsException(m["message"]?.ToString() ?? "The stream couldn't start.");
        }
    }

    /// <summary>What a "quit" means, for people, and whether it was a failure.</summary>
    public static (string text, bool failed) QuitMessage(JsonObject m, string name)
    {
        string reason = m["reason"]?.ToString() ?? "unknown";
        bool failed = m["error"] is JsonValue v && v.TryGetValue(out bool b) ? b : reason is not ("stopped" or "shutdown");
        string text = reason switch
        {
            "stopped" => "Stream ended",
            "shutdown" => $"{name} ended the session (rest mode, or it was turned off)",
            "in_use" => $"Another device is using Remote Play on {name}. End it there, then try again.",
            "refused" => $"{name} refused the session. If this keeps happening, pair it again (Devices › PlayStation › Forget, then Register).",
            "unreachable" => $"Couldn't reach {name}. Check it's on or in rest mode, on this network, with Remote Play turned on.",
            "version" => $"{name}'s Remote Play version isn't supported by this Vexel. Update Vexel.",
            "crashed" => $"Remote Play stopped on {name}. Try again.",
            "disconnected" => $"Lost the connection to {name}",
            "regist" => $"{name} didn't accept this device. Pair it again.",
            _ => m["message"]?.ToString() is { Length: > 0 } s ? s : "The stream ended",
        };
        return (text, failed);
    }

    private void OnMessage(JsonObject m)
    {
        switch (PsHelperClient.TypeOf(m))
        {
            case "rumble":
                Rumble?.Invoke(((int?)m["left"] ?? 0) / 255f, ((int?)m["right"] ?? 0) / 255f);
                break;
            case "trigger_effects":
                if (TriggerEffects is { } te) te(Trigger(m, "type_left", "left"), Trigger(m, "type_right", "right"));
                break;
            case "led":
                Led?.Invoke(Byte(m["r"]), Byte(m["g"]), Byte(m["b"]));
                break;
            case "player_index":
                PlayerIndex?.Invoke(Math.Clamp((int?)m["index"] ?? 0, 0, 15));
                break;
            case "dualsense_intensity":
                Intensity?.Invoke((int?)m["haptics"], (int?)m["triggers"]);
                break;
            case "stats":
                _helperLoss = (double?)m["packet_loss"] ?? 0;
                _helperRtt = (double?)m["rtt_ms"] ?? 0;
                break;
            case "audio_format":
                Log?.Invoke($"Sound: {m["codec"]}, {m["channels"]} ch, {((int?)m["rate"] ?? 48000) / 1000.0:0.#} kHz");
                break;
            case "login_pin_request":
                Log?.Invoke("The console wants its login PIN (set under its Parental Controls): Vexel can't enter it yet.");
                break;
            case "quit":
                bool connected;
                lock (_gate) connected = _connected;
                if (connected)
                {
                    var (text, failed) = QuitMessage(m, "The console");
                    End(text, failed);
                }
                break;
        }
    }

    private static byte Byte(JsonNode? n) => (byte)Math.Clamp((int?)n ?? 0, 0, 255);

    /// <summary>One trigger of a "trigger_effects" message: its mode and ten bytes.</summary>
    public static Input.TriggerEffect Trigger(JsonObject m, string typeKey, string dataKey)
    {
        Span<byte> p = stackalloc byte[10];
        p.Clear();
        if (m[dataKey] is JsonArray a)
            for (int i = 0; i < Math.Min(10, a.Count); i++) p[i] = Byte(a[i]);
        return Input.DualSenseTriggers.FromConsole(Byte(m[typeKey]), p);
    }

    private long _haptics;
    private uint _micSeq;
    /// <summary>Haptics packets so far.</summary>
    public long HapticsPackets => Interlocked.Read(ref _haptics);
    /// <summary>The helper's protocol version (2 has haptics and the microphone).</summary>
    public int Protocol => _helper?.Protocol ?? 1;

    /// <summary>Microphone on (unmuted: the console hears it) or off (protocol 2).</summary>
    public void SetMic(bool on) { if (Protocol >= 2) _helper?.Send("mic", ("on", on)); }

    /// <summary>One microphone packet (Opus, 48 kHz stereo, 10 ms, 40 bytes: <see cref="PsMicEncoder"/>).</summary>
    public void SendMic(byte[] opus) { if (Protocol >= 2) _helper?.SendMic(_micSeq++, opus); }

    private void OnVideo(PsVideoUnit u)
    {
        Interlocked.Increment(ref _frames);
        Interlocked.Add(ref _bytes, u.Data.Length);
        if (u.Recovered) Interlocked.Increment(ref _recovered);
        if (u.FramesLost > 0) Interlocked.Add(ref _lost, u.FramesLost);
        Frame?.Invoke(u.Data, (uint)(u.TimeUs * 9 / 100), u.Keyframe || IsKeyframe(u.Data));
    }

    /// <summary>Whether an Annex-B H.264 access unit holds an IDR slice or parameter sets.</summary>
    public static bool IsKeyframe(ReadOnlySpan<byte> d)
    {
        for (int i = 0; i + 3 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1 && (d[i + 3] & 0x1F) is 5 or 7) return true;
        return false;
    }

    /// <summary>Ask for a keyframe (after the decoder choked); at most twice a second.</summary>
    public void RequestKeyframe()
    {
        if (_helper is not { } h || NowMs - _lastKeyRequest < 500) return;
        _lastKeyRequest = NowMs;
        h.Send("keyframe");
    }

    public void SendInput(in PsControllerState s) => _helper?.SendPad(s);

    /// <summary>Put the console in rest mode (the stream ends).</summary>
    public void Standby() => _helper?.Send("standby");

    public PsStreamStats TakeStats()
    {
        double now = NowMs, dt = Math.Max(1, now - _statsAt);
        long b = Interlocked.Read(ref _bytes), db = b - _statsBytes;
        _statsAt = now; _statsBytes = b;
        return new PsStreamStats(Interlocked.Read(ref _frames), Interlocked.Read(ref _recovered), Interlocked.Read(ref _lost),
            Interlocked.Read(ref _audio), db * 8 / dt, _helperLoss * 100, _helperRtt);
    }

    private void End(string why, bool failed)
    {
        lock (_gate) { if (_ended) return; _ended = true; }
        Log?.Invoke(why);
        Ended?.Invoke(why, failed);
    }

    public void Dispose()
    {
        lock (_gate) _ended = true;
        if (_helper is not { } h) return;
        // "stop" first, so the console hears a goodbye; closing the pipe then ends the helper.
        var done = h.IsClosed ? Task.CompletedTask : h.WaitFor(m => PsHelperClient.TypeOf(m) == "quit", TimeSpan.FromSeconds(3), "stop");
        h.Send("stop");
        try { done.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        h.Dispose();
    }
}
