using System.Diagnostics;
using XStream.Core.Audio;

namespace XStream.Player;

/// <summary>
/// Play together voice for one side, host or guest: this player's microphone frames out (already past mute and push
/// to talk), everyone else's voice in, through a jitter buffer per person, into the speakers at the voice volume. Also
/// who's talking, for the panels: <see cref="TalkingChanged"/> fires when anyone starts or stops.
///
/// The speakers are only opened when the first voice arrives, so a stream where nobody talks opens nothing extra.
/// </summary>
public sealed class TogetherVoice : IDisposable
{
    /// <summary>Per-person volume steps (percent) in the panel and the launcher.</summary>
    public static readonly int[] VolumeSteps = [25, 50, 75, 100, 125, 150, 200];
    /// <summary>Microphone peak above which you count as talking (the same as the mic indicator).</summary>
    public const float TalkingLevel = 0.06f;

    private readonly Action<byte[], ushort> _send;
    private readonly Action<string> _log;
    private readonly bool _playback;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly VoiceMixer _mixer = new();
    private readonly object _lock = new();
    private readonly Timer _timer;
    private VoicePlayer? _player;
    private bool _playerFailed, _disposed, _enabled = true;
    private int _seq;
    private double _selfLoudMs = double.NegativeInfinity;
    private int _talkMask;

    /// <summary>Someone started or stopped talking (you included). Timer thread.</summary>
    public event Action? TalkingChanged;

    public long Sent { get; private set; }
    public long Received { get; private set; }
    public VoiceMixer Mixer => _mixer;
    public double NowMs => _clock.Elapsed.TotalMilliseconds;
    public string? PlayerInfo => _player?.DeviceInfo;

    /// <param name="send">Sends one Opus frame with its sequence number (to the host, or from the host to every guest).</param>
    /// <param name="playback">False: decode (for the speaking lights and tests) but open no speakers.</param>
    public TogetherVoice(Action<byte[], ushort> send, Action<string> log, bool playback = true)
    {
        _send = send;
        _log = log;
        _playback = playback;
        _timer = new Timer(_ => CheckTalking(), null, 100, 100);
    }

    /// <summary>Voice chat on: the microphone goes out and friends are heard. Off: neither (what's buffered fades out).</summary>
    public bool Enabled { get => _enabled; set => _enabled = value; }

    /// <summary>Voice volume, 0..1, separate from the game's.</summary>
    public float Volume { get => _mixer.Volume; set => _mixer.Volume = value; }

    /// <summary>One 20 ms microphone frame that passed the mute and push-to-talk gate, with its peak level. Microphone thread.</summary>
    public void OnMicFrame(byte[] opus, float level)
    {
        if (!_enabled || _disposed || opus.Length == 0) return;
        if (level > TalkingLevel) _selfLoudMs = NowMs;
        _send(opus, (ushort)Interlocked.Increment(ref _seq));
        Sent++;
    }

    /// <summary>Someone else's voice (speaker 0 is the host, otherwise a guest's slot). Network thread.</summary>
    public void OnVoice(int speaker, ushort seq, byte[] opus)
    {
        if (!_enabled || _disposed) return;
        Received++;
        EnsurePlayer();
        _mixer.Push(speaker, seq, opus, NowMs);
    }

    private void EnsurePlayer()
    {
        if (!_playback || _player is not null || _playerFailed) return;
        lock (_lock)
        {
            if (_player is not null || _playerFailed || _disposed) return;
            try
            {
                _player = new VoicePlayer(_mixer, () => NowMs);
                _log($"Voice chat: playing friends' voices ({_player.DeviceInfo}, decoder {_mixer.Buffer(0)?.DecoderName ?? "Opus"})");
            }
            catch (Exception ex) { _playerFailed = true; _log("Voice chat: can't play friends' voices (" + ex.Message + ")"); }
        }
    }

    /// <summary>You're talking: a loud microphone frame went out in the last moment.</summary>
    public bool SelfTalking => _enabled && NowMs - _selfLoudMs < VoiceJitterBuffer.TalkingHoldMs;
    public bool IsTalking(int speaker) => _enabled && _mixer.IsTalking(speaker, NowMs);

    public void SetMuted(int speaker, bool muted) => _mixer.SetMuted(speaker, muted);
    public bool IsMuted(int speaker) => _mixer.IsMuted(speaker);
    /// <summary>One person's volume in percent (100 = as they sent it, up to 200).</summary>
    public void SetVolumePct(int speaker, int pct) => _mixer.SetGain(speaker, Math.Clamp(pct, 0, 200) / 100f);
    public int VolumePct(int speaker) => (int)Math.Round(_mixer.GainOf(speaker) * 100);

    /// <summary>The next volume step up (dir 1) or down (-1) from <paramref name="pct"/>; 0 steps up and wraps (a press).</summary>
    public static int StepVolume(int pct, int dir)
    {
        int i = Array.FindIndex(VolumeSteps, v => v >= pct);
        if (i < 0) i = VolumeSteps.Length - 1;
        if (dir == 0) return VolumeSteps[(i + 1) % VolumeSteps.Length];
        return VolumeSteps[Math.Clamp(i + Math.Sign(dir), 0, VolumeSteps.Length - 1)];
    }

    /// <summary>Someone left: drop their buffer and their volume and mute (the slot may go to someone else).</summary>
    public void Forget(int speaker) => _mixer.Remove(speaker);

    /// <summary>Bits 0-3: speakers talking; bit 4: you.</summary>
    public int TalkingMask
    {
        get
        {
            int m = SelfTalking ? 1 << 4 : 0;
            for (int s = 0; s < VoiceMixer.MaxSpeakers; s++) if (IsTalking(s)) m |= 1 << s;
            return m;
        }
    }

    private void CheckTalking()
    {
        if (_disposed) return;
        int m = TalkingMask;
        if (Interlocked.Exchange(ref _talkMask, m) == m) return;
        try { TalkingChanged?.Invoke(); } catch (Exception ex) { _log("Voice chat: " + ex.Message); }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _timer.Dispose();
        _player?.Dispose();
        _mixer.Dispose();
    }
}
