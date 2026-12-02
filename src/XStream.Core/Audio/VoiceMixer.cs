namespace XStream.Core.Audio;

/// <summary>
/// Everyone's voice mixed into one stereo stream: a <see cref="VoiceJitterBuffer"/> per speaker (speaker ids are
/// Play together slots, 0 the host), each with its own volume and mute, under one voice volume that's separate from
/// the game's. A muted speaker is still decoded (cheap), so their speaking light still works. The sum is soft-limited
/// so several loud people at once can't clip harshly. Thread-safe.
/// </summary>
public sealed class VoiceMixer : IDisposable
{
    public const int MaxSpeakers = 4, FrameSamples = VoiceJitterBuffer.FrameSamples;
    /// <summary>Highest per-person volume (2 = twice as loud, for someone with a quiet microphone).</summary>
    public const float MaxGain = 2f;

    private readonly VoiceJitterBuffer?[] _buffers;
    private readonly float[] _gain;
    private readonly bool[] _muted;
    private readonly short[] _pcm = new short[FrameSamples];
    private readonly object _lock = new();
    private bool _disposed;
    private float _volume = 0.8f;

    /// <summary>Voice volume, 0..1 (on top of each person's own).</summary>
    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0, 1); }
    public long FramesMixed { get; private set; }

    /// <param name="speakers">How many people there can be (Play together: four; a voice party: eight).</param>
    public VoiceMixer(int speakers = MaxSpeakers)
    {
        _buffers = new VoiceJitterBuffer?[speakers];
        _gain = new float[speakers];
        Array.Fill(_gain, 1);
        _muted = new bool[speakers];
    }

    private bool Valid(int speaker) => speaker >= 0 && speaker < _buffers.Length;

    /// <summary>A voice packet from <paramref name="speaker"/>. Any thread.</summary>
    public void Push(int speaker, ushort seq, byte[] opus, double nowMs)
    {
        if (!Valid(speaker)) return;
        VoiceJitterBuffer b;
        lock (_lock)
        {
            if (_disposed) return;
            b = _buffers[speaker] ??= new VoiceJitterBuffer();
        }
        b.Push(seq, opus, nowMs);
    }

    /// <summary>
    /// The next 20 ms of everyone's voice, interleaved stereo (<see cref="FrameSamples"/> × 2 floats), replacing what's
    /// in <paramref name="stereo"/>. False (and silence) when nobody has anything to play.
    /// </summary>
    public bool Mix(Span<float> stereo, double nowMs)
    {
        var o = stereo[..(FrameSamples * 2)];
        o.Clear();
        bool any = false;
        lock (_lock)
        {
            if (_disposed) return false;
            for (int s = 0; s < _buffers.Length; s++)
            {
                if (_buffers[s] is not { } b || !b.Pull(_pcm, nowMs)) continue;
                any = true;
                if (_muted[s]) continue;
                float g = _gain[s] * _volume / 32768f;
                if (g <= 0) continue;
                for (int i = 0; i < FrameSamples; i++)
                {
                    float v = _pcm[i] * g;
                    o[2 * i] += v;
                    o[2 * i + 1] += v;
                }
            }
        }
        if (!any) return false;
        for (int i = 0; i < o.Length; i++) o[i] = SoftClip(o[i]);
        FramesMixed++;
        return true;
    }

    /// <summary>Unchanged up to 0.8, then eased towards 1 (never past it): no harsh clipping when several people shout at once.</summary>
    public static float SoftClip(float x)
    {
        float a = Math.Abs(x);
        if (a <= 0.8f) return x;
        return Math.Sign(x) * (0.8f + 0.2f * MathF.Tanh((a - 0.8f) / 0.2f));
    }

    /// <summary>One person's volume, 0..<see cref="MaxGain"/> (1 = as they sent it).</summary>
    public void SetGain(int speaker, float gain) { if (Valid(speaker)) lock (_lock) _gain[speaker] = Math.Clamp(gain, 0, MaxGain); }
    public float GainOf(int speaker) { if (!Valid(speaker)) return 1; lock (_lock) return _gain[speaker]; }
    public void SetMuted(int speaker, bool muted) { if (Valid(speaker)) lock (_lock) _muted[speaker] = muted; }
    public bool IsMuted(int speaker) { if (!Valid(speaker)) return false; lock (_lock) return _muted[speaker]; }

    /// <summary>Whether this person is talking now (their light in the panels), muted or not.</summary>
    public bool IsTalking(int speaker, double nowMs)
    {
        if (!Valid(speaker)) return false;
        VoiceJitterBuffer? b;
        lock (_lock) b = _buffers[speaker];
        return b?.IsTalking(nowMs) ?? false;
    }

    /// <summary>The buffer for one person (stats and tests), or null before their first packet.</summary>
    public VoiceJitterBuffer? Buffer(int speaker) { if (!Valid(speaker)) return null; lock (_lock) return _buffers[speaker]; }

    /// <summary>Someone left: drop their buffer, and reset their volume and mute (the slot may go to someone else).</summary>
    public void Remove(int speaker)
    {
        if (!Valid(speaker)) return;
        VoiceJitterBuffer? b;
        lock (_lock)
        {
            b = _buffers[speaker];
            _buffers[speaker] = null;
            _gain[speaker] = 1;
            _muted[speaker] = false;
        }
        b?.Dispose();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            for (int s = 0; s < _buffers.Length; s++) { _buffers[s]?.Dispose(); _buffers[s] = null; }
        }
    }
}
