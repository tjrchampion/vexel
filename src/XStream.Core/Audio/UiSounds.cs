using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using XStream.Core.Native;

namespace XStream.Core.Audio;

/// <summary>The launcher's own sounds: moving, choosing, going back, changing tab, a panel opening, and nothing further that way.</summary>
public enum UiSound { Move, Select, Back, Tab, Open, Edge, Notify }

/// <summary>
/// Vexel's navigation sounds, made here rather than shipped as files and in the same key as <see cref="BootSound"/>
/// (D major): short, soft and quiet, since they're heard hundreds of times. Played through SDL on Windows, Mac and Linux
/// from a thread of their own (the UI never waits for the sound card), overlapping ones mixed together. The output is
/// opened for the first sound and let go after a quiet spell, so it follows the default output and doesn't keep it awake.
/// </summary>
public static class UiSounds
{
    public const int Rate = 48_000;
    private const string Sdl = "SDL2";
    private const uint InitAudio = 0x10;
    private const ushort AudioF32Sys = 0x8120;
    private const int IdleMs = 20_000;

    /// <summary>On (Settings) and how loud, 0-1.</summary>
    public static bool Enabled { get; set; }
    public static double Volume { get; set; } = 0.5;
    public static Action<string>? Log { get; set; }

    private static readonly Dictionary<UiSound, float[]> Clips = Enum.GetValues<UiSound>().ToDictionary(s => s, Render);
    private static readonly BlockingCollection<UiSound> Queue = new(8);
    private static int _started;

    /// <summary>Plays one, if sounds are on. Returns straight away.</summary>
    public static void Play(UiSound sound)
    {
        if (!Enabled || Volume <= 0) return;
        if (Interlocked.Exchange(ref _started, 1) == 0)
            new Thread(Run) { IsBackground = true, Name = "vexel-ui-sounds" }.Start();
        Queue.TryAdd(sound); // full (the output's slow to open): dropped, not heard late
    }

    /// <summary>One sound, interleaved stereo floats. Public for tests.</summary>
    public static float[] Render(UiSound sound) => sound switch
    {
        UiSound.Move => Notes(0.07, (0, 1174.66, 0.16, 0.016)),                               // a soft tick
        UiSound.Select => Notes(0.22, (0, 587.33, 0.20, 0.05), (0.035, 880.00, 0.18, 0.06)),  // D up to A
        UiSound.Back => Notes(0.22, (0, 739.99, 0.16, 0.045), (0.04, 440.00, 0.18, 0.06)),    // F♯ down to A
        UiSound.Tab => Notes(0.16, (0, 880.00, 0.13, 0.03), (0.02, 1108.73, 0.11, 0.035)),
        UiSound.Open => Notes(0.34, (0, 440.00, 0.12, 0.07), (0.045, 587.33, 0.12, 0.08), (0.09, 739.99, 0.12, 0.09)),
        UiSound.Notify => Notes(0.34, (0, 880.00, 0.16, 0.06), (0.08, 1174.66, 0.16, 0.06)),           // A up to D: someone wants you
        _ => Notes(0.09, (0, 146.83, 0.24, 0.022)),                                           // a low, dull tap
    };

    /// <summary>Plucked notes (start, pitch, loudness, how fast it dies away), starting softly and ending at silence.</summary>
    private static float[] Notes(double seconds, params (double Start, double Freq, double Gain, double Decay)[] notes)
    {
        int n = (int)(seconds * Rate), fade = Rate / 100;
        var pcm = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Rate, v = 0;
            foreach (var (start, freq, gain, decay) in notes)
            {
                double u = t - start;
                if (u < 0) continue;
                double tone = Math.Sin(2 * Math.PI * freq * u) + 0.18 * Math.Sin(4 * Math.PI * freq * u) * Math.Exp(-u / decay);
                v += tone * gain * Math.Exp(-u / decay) * Math.Min(1, u / 0.003);
            }
            if (i > n - fade) v *= (n - i) / (double)fade;
            pcm[2 * i] = pcm[2 * i + 1] = (float)v;
        }
        return pcm;
    }

    /// <summary>What's still to be heard with a new sound laid over it, never louder than full scale. Public for tests.</summary>
    public static float[] Mix(ReadOnlySpan<float> playing, ReadOnlySpan<float> sound, double volume)
    {
        var mixed = new float[Math.Max(playing.Length, sound.Length)];
        playing.CopyTo(mixed);
        for (int i = 0; i < sound.Length; i++) mixed[i] = (float)Math.Clamp(mixed[i] + sound[i] * volume, -1, 1);
        return mixed;
    }

    private static void Run()
    {
        uint dev = 0;
        float[] queued = [];
        try
        {
            NativeLibs.Ensure();
            while (true)
            {
                if (!Queue.TryTake(out var sound, dev == 0 ? Timeout.Infinite : IdleMs))
                {
                    Close(ref dev);
                    continue;
                }
                if (dev == 0)
                {
                    queued = [];
                    if (SDL_InitSubSystem(InitAudio) != 0) continue;
                    var want = new AudioSpec { Freq = Rate, Format = AudioF32Sys, Channels = 2, Samples = 512 };
                    dev = SDL_OpenAudioDevice(IntPtr.Zero, 0, ref want, out _, 0);
                    if (dev == 0) { Log?.Invoke("Navigation sounds: no sound output"); SDL_QuitSubSystem(InitAudio); continue; } // try again next time
                    SDL_PauseAudioDevice(dev, 0);
                }
                // Held while the rest of what's playing is swapped for the mix, so the output can't take any in between.
                SDL_LockAudioDevice(dev);
                try
                {
                    int left = Math.Min(queued.Length, (int)(SDL_GetQueuedAudioSize(dev) / sizeof(float)));
                    queued = Mix(queued.AsSpan(queued.Length - left), Clips[sound], Volume);
                    SDL_ClearQueuedAudio(dev);
                    unsafe { fixed (float* p = queued) SDL_QueueAudio(dev, p, (uint)(queued.Length * sizeof(float))); }
                }
                finally { SDL_UnlockAudioDevice(dev); }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Enabled = false;
            Log?.Invoke("Navigation sounds: " + e.Message);
        }
    }

    private static void Close(ref uint dev)
    {
        SDL_CloseAudioDevice(dev);
        SDL_QuitSubSystem(InitAudio);
        dev = 0;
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
    [DllImport(Sdl)] private static extern void SDL_LockAudioDevice(uint dev);
    [DllImport(Sdl)] private static extern void SDL_UnlockAudioDevice(uint dev);
    [DllImport(Sdl)] private static extern uint SDL_GetQueuedAudioSize(uint dev);
    [DllImport(Sdl)] private static extern void SDL_ClearQueuedAudio(uint dev);
    [DllImport(Sdl)] private static extern unsafe int SDL_QueueAudio(uint dev, float* data, uint len);

    /// <summary>A WAV of them all, a second apart (for listening to them).</summary>
    public static byte[] Wav()
    {
        var all = Enum.GetValues<UiSound>();
        var pcm = new float[all.Length * Rate * 2];
        for (int i = 0; i < all.Length; i++) Clips[all[i]].CopyTo(pcm, i * Rate * 2);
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
