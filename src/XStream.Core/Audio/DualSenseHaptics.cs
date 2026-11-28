using System.Buffers.Binary;
using System.Runtime.InteropServices;
using XStream.Core.Native;

namespace XStream.Core.Audio;

/// <summary>Where a PlayStation stream's haptics go.</summary>
public enum HapticsRoute
{
    /// <summary>The DualSense's own actuators, through its USB audio device (channels 3 and 4).</summary>
    Actuators,
    /// <summary>Plain rumble worked out from the haptics (Bluetooth, another controller, or haptics turned off).</summary>
    Rumble,
}

/// <summary>
/// PS5 games play the DualSense's haptics as sound: 3 kHz stereo, 16-bit, one 10 ms packet at a time (left actuator,
/// right actuator). On a USB cable the DualSense is also a four-channel sound card whose channels 3 and 4 drive the
/// actuators, so the packets are raised to 48 kHz and played there. Over Bluetooth there's no such sound card: the
/// haptics are turned into rumble instead.
/// </summary>
public static class DualSenseHaptics
{
    public const int InputRate = 3000, OutputRate = 48_000, Factor = OutputRate / InputRate, OutputChannels = 4;

    /// <summary>How the DualSense's sound card is named: "DualSense Wireless Controller" (Linux, macOS), "Wireless Controller" (Windows).</summary>
    public static string? FindDevice(IEnumerable<string> outputs) =>
        outputs.FirstOrDefault(n => n.Contains("DualSense", StringComparison.OrdinalIgnoreCase))
        ?? outputs.FirstOrDefault(n => n.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Actuators when HD haptics are on, the controller is a DualSense, it isn't on Bluetooth and its sound card is
    /// there (it only is on USB); rumble otherwise. A DualSense known to be on Bluetooth never gets another pad's
    /// sound card.
    /// </summary>
    public static HapticsRoute Route(bool hdHaptics, bool dualSense, string? audioDevice, Input.PadLink link = Input.PadLink.Unknown) =>
        hdHaptics && dualSense && link != Input.PadLink.Bluetooth && audioDevice is { Length: > 0 } ? HapticsRoute.Actuators : HapticsRoute.Rumble;

    /// <summary>
    /// A packet's strength as rumble (0..1 for the left and right actuators): the mean level, with a small floor so
    /// silence is still.
    /// </summary>
    public static (float Left, float Right) Strength(ReadOnlySpan<byte> pcm)
    {
        int frames = pcm.Length / 4;
        if (frames == 0) return (0, 0);
        long l = 0, r = 0;
        for (int i = 0; i < frames; i++)
        {
            l += Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4)..]));
            r += Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4 + 2)..]));
        }
        static float S(long sum, int n) { float v = sum * 2f / n / 32768f; return v < 0.003f ? 0 : Math.Min(1, v); }
        return (S(l, frames), S(r, frames));
    }

    /// <summary>
    /// 3 kHz stereo to 48 kHz four-channel: channels 1-2 silent, 3-4 the actuators, linearly interpolated from the last
    /// frame of the packet before (<paramref name="prev"/>, updated), so packets join without a click.
    /// </summary>
    public static short[] Upsample(ReadOnlySpan<byte> pcm, ref (short L, short R) prev, float gain = 1)
    {
        int frames = pcm.Length / 4;
        var o = new short[frames * Factor * OutputChannels];
        int k = 0;
        for (int i = 0; i < frames; i++)
        {
            short l = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4)..]), r = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 4 + 2)..]);
            for (int j = 1; j <= Factor; j++)
            {
                float t = j / (float)Factor;
                o[k + 2] = Clip((prev.L + (l - prev.L) * t) * gain);
                o[k + 3] = Clip((prev.R + (r - prev.R) * t) * gain);
                k += OutputChannels;
            }
            prev = (l, r);
        }
        return o;
    }

    private static short Clip(float v) => (short)Math.Clamp((int)MathF.Round(v), short.MinValue, short.MaxValue);
}

/// <summary>Somewhere haptics packets can be played (the DualSense's sound card; a recorder in tests).</summary>
public interface IHapticsSink : IDisposable
{
    void Push(ReadOnlySpan<byte> pcm);
    float Gain { get; set; }
}

/// <summary>
/// A PlayStation stream's haptics: each packet goes to the DualSense's actuators when it's on USB (and HD haptics are
/// on), else becomes rumble on whichever controller is playing. Decides again when the controller or the settings
/// change, and looks for the sound card at most every few seconds (a cable plugged in mid-stream is found).
/// </summary>
public sealed class HapticsOutput(
    Input.IGamepadBackend? backend, Func<Input.DualSenseSettings> settings, Func<int> pad, Func<float> strength,
    Func<IReadOnlyList<string>> outputs, Func<string, IHapticsSink> open) : IDisposable
{
    private readonly object _lock = new();
    private IHapticsSink? _sink;
    private string? _device;
    private bool _looked;
    private long _lookedAt = long.MinValue;
    private (float L, float R) _lastRumble;
    private int _rumblePad = -1;
    /// <summary>How long one rumble from haptics lasts: a little over the gap between packets, so it stops by itself when they do.</summary>
    public const int RumbleMs = 60;
    /// <summary>The console's own haptics intensity (0 off, 1 strong, 2 medium, 3 weak).</summary>
    public int ConsoleIntensity { get; set; } = 1;

    public HapticsRoute Route { get; private set; } = HapticsRoute.Rumble;
    public long ToActuators { get; private set; }
    public long ToRumble { get; private set; }

    public void Push(byte[] pcm)
    {
        lock (_lock)
        {
            if (ConsoleIntensity == 0) return; // vibration turned off on the console
            float gain = Math.Clamp(strength(), 0, 1) * ConsoleIntensity switch { 2 => 0.7f, 3 => 0.4f, _ => 1f };
            int p = pad();
            var s = settings();
            var extras = backend?.Extras(p) ?? default;
            bool dualSense = extras.DualSense;
            long now = Environment.TickCount64;
            if (s.Haptics && dualSense && extras.Link != Input.PadLink.Bluetooth && (!_looked || (_device is null && now - _lookedAt > 5000)))
            {
                _looked = true; _lookedAt = now;
                try { _device = DualSenseHaptics.FindDevice(outputs()); } catch (Exception) { _device = null; }
            }
            Route = DualSenseHaptics.Route(s.Haptics, dualSense, _device, extras.Link);
            if (Route == HapticsRoute.Actuators)
            {
                try { _sink ??= open(_device!); }
                catch (Exception) { _device = null; Route = HapticsRoute.Rumble; }
            }
            if (Route == HapticsRoute.Rumble && extras.Link == Input.PadLink.Bluetooth && _sink is not null) { _sink.Dispose(); _sink = null; } // cable pulled
            if (Route == HapticsRoute.Actuators && _sink is { } sink)
            {
                sink.Gain = gain;
                sink.Push(pcm);
                ToActuators++;
                return;
            }
            if (backend is null) return;
            var (l, r) = DualSenseHaptics.Strength(pcm);
            (l, r) = (l * gain, r * gain);
            bool still = l == 0 && r == 0;
            if (still && _lastRumble == (0, 0) && p == _rumblePad) return;
            if (!still && p == _rumblePad && Math.Abs(l - _lastRumble.L) < 0.02f && Math.Abs(r - _lastRumble.R) < 0.02f) return;
            _lastRumble = (l, r); _rumblePad = p;
            backend.Rumble(p, l, r, 0, 0, still ? 0 : RumbleMs);
            ToRumble++;
        }
    }

    public void Dispose()
    {
        lock (_lock) { _sink?.Dispose(); _sink = null; }
    }
}

/// <summary>
/// Plays haptics packets on the DualSense's sound card (SDL audio, 48 kHz, four channels, found by name). Packets
/// arriving faster than they play are dropped rather than queued, so the haptics stay in step with the picture.
/// </summary>
public sealed unsafe class DualSenseHapticsPlayer : IHapticsSink
{
    private const string Sdl = "SDL2";
    private const uint InitAudio = 0x10;
    private const ushort AudioS16Sys = 0x8010;

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioSpec
    {
        public int Freq; public ushort Format; public byte Channels; public byte Silence;
        public ushort Samples; public ushort Padding; public uint Size; public IntPtr Callback; public IntPtr UserData;
    }

    [DllImport(Sdl)] private static extern int SDL_InitSubSystem(uint flags);
    [DllImport(Sdl)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Sdl)] private static extern uint SDL_OpenAudioDevice(IntPtr device, int iscapture, ref AudioSpec desired, out AudioSpec obtained, int allowedChanges);
    [DllImport(Sdl)] private static extern void SDL_CloseAudioDevice(uint dev);
    [DllImport(Sdl)] private static extern void SDL_PauseAudioDevice(uint dev, int pause);
    [DllImport(Sdl)] private static extern int SDL_QueueAudio(uint dev, short* data, uint len);
    [DllImport(Sdl)] private static extern uint SDL_GetQueuedAudioSize(uint dev);
    [DllImport(Sdl)] private static extern IntPtr SDL_GetError();
    [DllImport(Sdl)] private static extern int SDL_GetNumAudioDevices(int iscapture);
    [DllImport(Sdl)] private static extern IntPtr SDL_GetAudioDeviceName(int index, int iscapture);

    static DualSenseHapticsPlayer() => NativeLibs.Ensure();

    /// <summary>Most haptics allowed to wait in the device's queue.</summary>
    public const double MaxQueuedMs = 40;
    private readonly object _lock = new();
    private uint _dev;
    private (short, short) _prev;

    public string DeviceName { get; }
    public int Channels { get; }
    public long Packets { get; private set; }
    public long Dropped { get; private set; }
    /// <summary>0..1 (the console's haptics intensity setting, or Vexel's rumble strength).</summary>
    public float Gain { get; set; } = 1;

    /// <summary>The system's sound outputs (names).</summary>
    public static IReadOnlyList<string> Outputs()
    {
        if (SDL_InitSubSystem(InitAudio) != 0) return [];
        try
        {
            var names = new List<string>();
            int n = SDL_GetNumAudioDevices(0);
            for (int i = 0; i < n; i++)
                if (Marshal.PtrToStringUTF8(SDL_GetAudioDeviceName(i, 0)) is { Length: > 0 } name) names.Add(name);
            return names;
        }
        finally { SDL_QuitSubSystem(InitAudio); }
    }

    /// <summary>Open the DualSense's sound card by name. Throws if it can't be opened.</summary>
    public DualSenseHapticsPlayer(string device)
    {
        if (SDL_InitSubSystem(InitAudio) != 0) throw new InvalidOperationException("SDL audio: " + Err());
        var want = new AudioSpec { Freq = DualSenseHaptics.OutputRate, Format = AudioS16Sys, Channels = DualSenseHaptics.OutputChannels, Samples = 480 };
        var name = Marshal.StringToCoTaskMemUTF8(device);
        try { _dev = SDL_OpenAudioDevice(name, 0, ref want, out var have, 0); Channels = have.Channels; }
        finally { Marshal.FreeCoTaskMem(name); }
        if (_dev == 0) { SDL_QuitSubSystem(InitAudio); throw new InvalidOperationException($"Couldn't open {device}: {Err()}"); }
        DeviceName = device;
        SDL_PauseAudioDevice(_dev, 0);
    }

    /// <summary>One haptics packet (3 kHz stereo s16le).</summary>
    public void Push(ReadOnlySpan<byte> pcm)
    {
        lock (_lock)
        {
            if (_dev == 0) return;
            double queuedMs = SDL_GetQueuedAudioSize(_dev) / (double)(2 * DualSenseHaptics.OutputChannels) * 1000 / DualSenseHaptics.OutputRate;
            var o = DualSenseHaptics.Upsample(pcm, ref _prev, Gain);
            if (queuedMs > MaxQueuedMs) { Dropped++; return; }
            fixed (short* p = o) SDL_QueueAudio(_dev, p, (uint)(o.Length * 2));
            Packets++;
        }
    }

    private static string Err() => Marshal.PtrToStringUTF8(SDL_GetError()) ?? "";

    public void Dispose()
    {
        lock (_lock)
        {
            if (_dev == 0) return;
            SDL_CloseAudioDevice(_dev);
            _dev = 0;
            SDL_QuitSubSystem(InitAudio);
        }
    }
}
