using System.Runtime.InteropServices;
using XStream.Core.Native;

namespace XStream.Core.Audio;

/// <summary>
/// Plays a <see cref="VoiceMixer"/> through the same speakers or headphones as the game. It opens its own output
/// stream on the default device, and the system mixes it with the game's sound: friends' voices and the console's
/// sound come from different clocks, and the game player trims its queue to stay in step with the picture, so keeping
/// voice separate means neither one's catch-up can glitch the other. Pulled on the device's clock: a 20 ms frame is
/// mixed whenever less than <see cref="TargetMs"/> is waiting, so the device never runs ahead or behind the voices.
/// </summary>
public sealed unsafe class VoicePlayer : IDisposable
{
    private const string Sdl = "SDL2";
    private const uint InitAudio = 0x10;
    private const ushort AudioF32Sys = 0x8120;
    private const int SampleRate = 48_000, Channels = 2;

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
    [DllImport(Sdl)] private static extern int SDL_QueueAudio(uint dev, float* data, uint len);
    [DllImport(Sdl)] private static extern uint SDL_GetQueuedAudioSize(uint dev);
    [DllImport(Sdl)] private static extern IntPtr SDL_GetError();

    static VoicePlayer() => NativeLibs.Ensure();

    private readonly VoiceMixer _mixer;
    private readonly Func<double> _clock;
    private readonly object _lock = new();
    private uint _dev;
    private volatile bool _disposed;
    private readonly Thread _thread;

    /// <summary>Voice waiting in the device's queue that the player aims for (on top of the jitter buffers' 60 ms).</summary>
    public double TargetMs { get; set; } = 40;
    public long FramesPlayed { get; private set; }
    public string DeviceInfo { get; }

    /// <param name="clock">Milliseconds, the same clock the packets were pushed with.</param>
    public VoicePlayer(VoiceMixer mixer, Func<double> clock)
    {
        _mixer = mixer;
        _clock = clock;
        if (SDL_InitSubSystem(InitAudio) != 0) throw new InvalidOperationException("SDL audio: " + Marshal.PtrToStringUTF8(SDL_GetError()));
        var want = new AudioSpec { Freq = SampleRate, Format = AudioF32Sys, Channels = Channels, Samples = 256 };
        _dev = SDL_OpenAudioDevice(IntPtr.Zero, 0, ref want, out var have, 0);
        if (_dev == 0) { SDL_QuitSubSystem(InitAudio); throw new InvalidOperationException("No audio output for voice: " + Marshal.PtrToStringUTF8(SDL_GetError())); }
        DeviceInfo = $"{have.Freq / 1000.0:0.#} kHz, {have.Channels} ch";
        SDL_PauseAudioDevice(_dev, 0);
        _thread = new Thread(Loop) { IsBackground = true, Name = "vexel-voice", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Loop()
    {
        using var _games = WindowsStreaming.GameThread();
        var buf = new float[VoiceMixer.FrameSamples * Channels];
        while (!_disposed)
        {
            bool queuedOne = false;
            lock (_lock)
            {
                if (_disposed || _dev == 0) return;
                double queuedMs = SDL_GetQueuedAudioSize(_dev) / (double)(sizeof(float) * Channels) * 1000 / SampleRate;
                if (queuedMs < TargetMs && _mixer.Mix(buf, _clock()))
                {
                    fixed (float* p = buf) SDL_QueueAudio(_dev, p, (uint)(buf.Length * sizeof(float)));
                    FramesPlayed++;
                    queuedOne = true;
                }
            }
            if (!queuedOne) Thread.Sleep(3);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_dev != 0) { SDL_CloseAudioDevice(_dev); _dev = 0; SDL_QuitSubSystem(InitAudio); }
        }
        if (Thread.CurrentThread != _thread) _thread.Join(500);
    }
}
