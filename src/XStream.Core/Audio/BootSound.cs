using System.Runtime.InteropServices;
using XStream.Core.Native;

namespace XStream.Core.Audio;

/// <summary>
/// Vexel's startup sound, made here rather than shipped as a file: a soft rising swell as the logo arrives, a warm low
/// note as it lands, then two bell notes as the logo's two waves appear (A, then the D above, with a quiet F♯ over them:
/// D major), with a little room around them. About two seconds, timed to <c>BootIntroView</c>. Played through SDL (the
/// same output as games) on Windows, Mac and Linux.
/// </summary>
public static class BootSound
{
    public const int Rate = 48_000;
    public const double Seconds = 2.4;
    private const string Sdl = "SDL2";
    private const uint InitAudio = 0x10;
    private const ushort AudioF32Sys = 0x8120;

    /// <summary>When each part starts (seconds), for the animation to match.</summary>
    public const double Land = 0.32, Wave1 = 0.56, Wave2 = 0.76;

    /// <summary>The sound, interleaved stereo floats, peaking at about -7 dB.</summary>
    public static float[] Render()
    {
        int n = (int)(Seconds * Rate);
        var l = new double[n];
        var r = new double[n];
        void Add(int i, double v, double pan) { l[i] += v * (1 - pan) * 0.5 * 1.4142; r[i] += v * (1 + pan) * 0.5 * 1.4142; }

        // The swell: noise through a low-pass filter that opens up, rising and falling over 0.45 s.
        var rng = new Random(7);
        double lp = 0;
        for (int i = 0; i < (int)(0.45 * Rate); i++)
        {
            double t = i / (double)Rate;
            double cutoff = 300 + 3700 * (t / 0.45);
            double a = 1 - Math.Exp(-2 * Math.PI * cutoff / Rate);
            lp += a * (rng.NextDouble() * 2 - 1 - lp);
            double env = Math.Pow(Math.Sin(Math.PI * t / 0.45), 2);
            Add(i, lp * env * 0.22, Math.Sin(t * 9) * 0.3);
        }

        // The landing: a low D whose pitch settles from above, and a warm D an octave up underneath.
        double phase = 0;
        for (int i = (int)(Land * Rate); i < n; i++)
        {
            double t = i / (double)Rate - Land;
            double f = 73.42 + (110 - 73.42) * Math.Exp(-t / 0.03);
            phase += 2 * Math.PI * f / Rate;
            double attack = Math.Min(1, t / 0.004);
            Add(i, attack * (Math.Sin(phase) * Math.Exp(-t / 0.22) * 0.38 + Math.Sin(2 * Math.PI * 146.83 * t) * Math.Exp(-t / 0.8) * 0.10), 0);
        }

        Bell(Add, n, Wave1, 440.00, 0.20, 0.75, -0.3, 0.005);
        Bell(Add, n, Wave2, 587.33, 0.17, 0.95, 0.3, 0.005);
        Bell(Add, n, Wave2 + 0.2, 739.99, 0.07, 1.0, 0, 0.04);

        // A little room: a few quiet echoes, crossing between the sides.
        var outL = new double[n];
        var outR = new double[n];
        (double Delay, double Gain, bool Cross)[] taps = [(0.113, 0.26, true), (0.211, 0.17, false), (0.317, 0.11, true), (0.43, 0.06, false)];
        for (int i = 0; i < n; i++)
        {
            outL[i] = l[i];
            outR[i] = r[i];
            foreach (var (delay, gain, cross) in taps)
            {
                int j = i - (int)(delay * Rate);
                if (j < 0) continue;
                outL[i] += gain * (cross ? r[j] : l[j]);
                outR[i] += gain * (cross ? l[j] : r[j]);
            }
        }

        // Fade the last 0.25 s and bring the peak to 0.45.
        double peak = 1e-9;
        for (int i = 0; i < n; i++) peak = Math.Max(peak, Math.Max(Math.Abs(outL[i]), Math.Abs(outR[i])));
        var pcm = new float[n * 2];
        int fade = (int)(0.25 * Rate);
        for (int i = 0; i < n; i++)
        {
            double g = 0.45 / peak * (i > n - fade ? (n - i) / (double)fade : 1);
            pcm[2 * i] = (float)(outL[i] * g);
            pcm[2 * i + 1] = (float)(outR[i] * g);
        }
        return pcm;
    }

    /// <summary>A bell: a few partials, the higher ones dying away faster.</summary>
    private static void Bell(Action<int, double, double> add, int n, double start, double freq, double gain, double decay, double pan, double attackSecs)
    {
        (double Ratio, double Amp)[] partials = [(1, 1), (2, 0.32), (3, 0.12), (4.2, 0.05)];
        for (int i = (int)(start * Rate); i < n; i++)
        {
            double t = i / (double)Rate - start;
            double v = 0;
            foreach (var (ratio, amp) in partials)
                v += amp * Math.Sin(2 * Math.PI * freq * ratio * t + ratio * 0.3 * Math.Sin(2 * Math.PI * 5 * t)) * Math.Exp(-t * ratio / decay);
            add(i, v * gain * Math.Min(1, t / attackSecs), pan);
        }
    }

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
    [DllImport(Sdl)] private static extern unsafe int SDL_QueueAudio(uint dev, float* data, uint len);

    /// <summary>Plays it in the background (nothing happens if there's no sound output).</summary>
    public static void Play(Action<string>? log = null)
    {
        var thread = new Thread(() =>
        {
            try
            {
                NativeLibs.Ensure();
                var pcm = Render();
                if (SDL_InitSubSystem(InitAudio) != 0) return;
                try
                {
                    var want = new AudioSpec { Freq = Rate, Format = AudioF32Sys, Channels = 2, Samples = 1024 };
                    uint dev = SDL_OpenAudioDevice(IntPtr.Zero, 0, ref want, out _, 0);
                    if (dev == 0) return;
                    unsafe { fixed (float* p = pcm) SDL_QueueAudio(dev, p, (uint)(pcm.Length * sizeof(float))); }
                    SDL_PauseAudioDevice(dev, 0);
                    Thread.Sleep(TimeSpan.FromSeconds(Seconds + 0.3));
                    SDL_CloseAudioDevice(dev);
                }
                finally { SDL_QuitSubSystem(InitAudio); }
            }
            catch (Exception e) { log?.Invoke("Startup sound: " + e.Message); }
        }) { IsBackground = true, Name = "vexel-boot-sound" };
        thread.Start();
    }

    /// <summary>A WAV file of it (for listening to it, and the tests).</summary>
    public static byte[] Wav()
    {
        var pcm = Render();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int bytes = pcm.Length * 2;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write(bytes);
        foreach (var s in pcm) w.Write((short)Math.Clamp(s * 32767, -32768, 32767));
        return ms.ToArray();
    }
}
