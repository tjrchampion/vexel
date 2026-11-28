namespace XStream.Core.Audio;

/// <summary>
/// One person's voice on its way to the speakers: Opus packets arrive in any order (some late, some lost) and 20 ms
/// of sound comes out each time the playback side asks, on the playback device's clock.
///
///  - Talking starts once <see cref="StartPackets"/> are waiting (60 ms), or the first has waited that long: enough
///    to ride out ordinary jitter without adding much delay.
///  - A missing packet is rebuilt from the forward error correction in the one after it when that has arrived, and
///    otherwise filled by Opus concealment (a smooth continuation); after <see cref="MaxConcealed"/> in a row with
///    nothing waiting the person has stopped talking (or muted), and it goes quiet until the next packet.
///  - A gap longer than that with packets waiting after it is skipped, not concealed.
///  - Packets too late to play (already concealed or skipped) and repeats are dropped; more than
///    <see cref="MaxPackets"/> waiting (a burst after a stall) is cut back to the start depth, so the lag never builds.
/// Thread-safe: the network thread pushes, the playback thread pulls.
/// </summary>
public sealed class VoiceJitterBuffer : IDisposable
{
    public const int SampleRate = 48_000, FrameSamples = SampleRate / 50;
    /// <summary>A decoded frame louder than this (peak, 0..1) counts as talking.</summary>
    public const float TalkingLevel = 0.04f;
    /// <summary>How long the speaking light stays on after the last loud frame.</summary>
    public const double TalkingHoldMs = 350;

    public int StartPackets { get; init; } = 3;
    public int MaxPackets { get; init; } = 12;
    public int MaxConcealed { get; init; } = 4;

    private readonly IOpusDecoder _dec = IOpusDecoder.Create(SampleRate, 1);
    private readonly SortedDictionary<long, byte[]> _packets = new();
    private readonly object _lock = new();
    private readonly short[] _pcm = new short[5760];
    private long _highest = -1;  // newest sequence number seen, unwrapped
    private long _next;          // the one to play next
    private long _played = -1;   // the last one played, concealed or skipped (anything at or before it is too late)
    private bool _playing;
    private double _firstHeldMs;
    private int _missRun;
    private bool _disposed;

    public long Decoded { get; private set; }
    /// <summary>Lost packets rebuilt from the next packet's forward error correction.</summary>
    public long Recovered { get; private set; }
    /// <summary>Frames filled by Opus concealment (lost, or still on the way when their turn came).</summary>
    public long Concealed { get; private set; }
    /// <summary>Arrived after their turn (already concealed or skipped).</summary>
    public long Late { get; private set; }
    public long Duplicates { get; private set; }
    /// <summary>Dropped to cut the lag after a burst.</summary>
    public long Dropped { get; private set; }
    /// <summary>Lost in a gap too long to fill.</summary>
    public long Skipped { get; private set; }
    /// <summary>Peak of the last frame played, 0..1.</summary>
    public float Level { get; private set; }
    /// <summary>When a frame was last louder than <see cref="TalkingLevel"/> (on the caller's clock).</summary>
    public double LastLoudMs { get; private set; } = double.NegativeInfinity;
    public bool Playing { get { lock (_lock) return _playing; } }
    public int Waiting { get { lock (_lock) return _packets.Count; } }
    public string DecoderName => _dec.Name;

    /// <summary>Talking now: playing, and a loud frame within the last <see cref="TalkingHoldMs"/>.</summary>
    public bool IsTalking(double nowMs) => nowMs - LastLoudMs < TalkingHoldMs;

    private long Extend(ushort seq)
    {
        // Unwrap the 16-bit counter around the newest seen; start high so reordering before the first is fine.
        if (_highest < 0) return (1L << 20) + seq;
        return _highest + (short)(ushort)(seq - (ushort)_highest);
    }

    /// <summary>One Opus packet with its sequence number. Any thread.</summary>
    public void Push(ushort seq, byte[] opus, double nowMs)
    {
        if (opus.Length == 0) return;
        lock (_lock)
        {
            if (_disposed) return;
            long e = Extend(seq);
            if (e <= _played) { Late++; return; }
            if (!_packets.TryAdd(e, opus)) { Duplicates++; return; }
            if (e > _highest) _highest = e;
            if (!_playing && _packets.Count == 1) _firstHeldMs = nowMs;
            if (_packets.Count > MaxPackets)
                while (_packets.Count > StartPackets)
                {
                    long k = _packets.Keys.First();
                    _packets.Remove(k);
                    Dropped++;
                    _played = Math.Max(_played, k);
                    if (_next <= k) _next = k + 1;
                }
        }
    }

    /// <summary>
    /// The next 20 ms into <paramref name="pcm"/> (<see cref="FrameSamples"/> mono samples). False, with nothing
    /// written, while there's nothing to play (not talking, or still filling).
    /// </summary>
    public bool Pull(Span<short> pcm, double nowMs)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (!_playing)
            {
                if (_packets.Count == 0) return false;
                if (_packets.Count < StartPackets && nowMs - _firstHeldMs < StartPackets * 20.0) return false;
                _playing = true;
                _next = _packets.Keys.First();
                _missRun = 0;
            }
            // A long hole with packets after it: jump to them (filling it would only add lag).
            if (!_packets.ContainsKey(_next) && _packets.Count > 0 && _packets.Keys.First() - _next > MaxConcealed)
            {
                long first = _packets.Keys.First();
                Skipped += first - _next;
                _next = first;
            }
            if (_packets.Remove(_next, out var packet))
            {
                if (!Decode(packet, fec: false, pcm, nowMs)) Concealed++;
                else Decoded++;
                _missRun = 0;
            }
            else if (_packets.TryGetValue(_next + 1, out var after))
            {
                // Lost (or late) and the next one is here: its FEC copy stands in.
                if (Decode(after, fec: true, pcm, nowMs)) Recovered++; else Concealed++;
                _missRun = 0;
            }
            else
            {
                if (_packets.Count == 0 && _missRun >= MaxConcealed)
                {
                    // Stopped talking (or muted): quiet until the next packet, which starts a fresh fill.
                    _playing = false;
                    Level = 0;
                    return false;
                }
                Decode(null, fec: false, pcm, nowMs);
                Concealed++;
                _missRun++;
            }
            _played = _next;
            _next++;
            return true;
        }
    }

    /// <summary>Decode (or conceal, with no data) into exactly one frame of <paramref name="pcm"/>. False if the packet wouldn't decode (silence then).</summary>
    private bool Decode(byte[]? data, bool fec, Span<short> pcm, double nowMs)
    {
        int n;
        try { n = _dec.Decode(data, _pcm, data is null || fec ? FrameSamples : _pcm.Length, fec); }
        catch { n = -1; }
        var frame = pcm[..FrameSamples];
        if (n <= 0) { frame.Clear(); Level = 0; return false; }
        int k = Math.Min(n, FrameSamples);
        _pcm.AsSpan(0, k).CopyTo(frame);
        if (k < FrameSamples) frame[k..].Clear();
        Level = VoiceEncoder.Peak(frame);
        if (data is not null && Level > TalkingLevel) LastLoudMs = nowMs;
        return true;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _packets.Clear();
            _dec.Dispose();
        }
    }
}
