namespace XStream.Core.Live;

/// <summary>
/// Timestamps for the broadcast, in ms from its first keyframe. Both tracks start from when their packets arrived
/// (that is what keeps them in step: the console's audio and video RTP clocks have unrelated starting points), then
/// run on the stream's own clocks so there's no network jitter in them: video on its 90 kHz RTP timestamps, audio
/// on the count of samples. If a clock and the arrival times drift apart by more than <see cref="JumpMs"/> (a
/// reconnect restarting the RTP clock, a long gap in the audio) that track starts again from the arrival time.
/// Video timestamps never go backwards. Not thread-safe (the broadcaster's worker owns it).
/// </summary>
public sealed class LiveTimeline(double jumpMs = 1000, int sampleRate = 48_000)
{
    public double JumpMs { get; } = jumpMs;
    private double _origin = double.NaN;

    private bool _vStarted;
    private uint _lastRtp;
    private long _rtp, _vAnchorTicks;
    private double _vAnchorMs, _lastVideo;

    private bool _aStarted;
    private long _samples;
    private readonly List<(long sample, double ms)> _anchors = [];

    /// <summary>The first keyframe has been placed (time 0); audio before it is dropped.</summary>
    public bool Started => !double.IsNaN(_origin);
    /// <summary>Times either track started again from its arrival time (for the log).</summary>
    public int Resyncs { get; private set; }

    /// <summary>A video frame's time. The first call sets time 0 (call it with a keyframe).</summary>
    public double Video(uint rtpTimestamp, double arrivalMs)
    {
        if (!Started) _origin = arrivalMs;
        double arrival = arrivalMs - _origin;
        if (!_vStarted)
        {
            _vStarted = true; _lastRtp = rtpTimestamp; _rtp = 0;
            _vAnchorTicks = 0; _vAnchorMs = arrival; _lastVideo = arrival;
            return arrival;
        }
        _rtp += (int)(rtpTimestamp - _lastRtp); // signed difference: survives the 32-bit wrap
        _lastRtp = rtpTimestamp;
        double t = _vAnchorMs + (_rtp - _vAnchorTicks) / 90.0;
        if (Math.Abs(t - arrival) > JumpMs)
        {
            Resyncs++;
            _vAnchorTicks = _rtp; _vAnchorMs = Math.Max(arrival, _lastVideo);
            t = _vAnchorMs;
        }
        t = Math.Max(t, _lastVideo);
        _lastVideo = t;
        return t;
    }

    /// <summary>
    /// Audio decoded from a packet that arrived at <paramref name="arrivalMs"/>: <paramref name="samples"/> more
    /// samples in the encoder's input. Returns false (drop it) before the first keyframe.
    /// </summary>
    public bool Audio(int samples, double arrivalMs)
    {
        if (!Started) return false;
        // The packet's first sample, by arrival: it arrived as its last one was captured.
        double arrival = arrivalMs - _origin - samples * 1000.0 / sampleRate;
        if (!_aStarted || Math.Abs(SampleMs(_samples) - arrival) > JumpMs)
        {
            if (_aStarted) Resyncs++;
            _aStarted = true;
            _anchors.Add((_samples, Math.Max(arrival, 0)));
            if (_anchors.Count > 32) _anchors.RemoveAt(0);
        }
        _samples += samples;
        return true;
    }

    /// <summary>Samples handed to the encoder so far.</summary>
    public long Samples => _samples;

    /// <summary>The time of input sample <paramref name="index"/> (an encoded packet's first sample, after the encoder's delay).</summary>
    public double SampleMs(long index)
    {
        if (_anchors.Count == 0) return 0;
        var a = _anchors[0];
        for (int i = _anchors.Count - 1; i >= 0; i--)
            if (_anchors[i].sample <= index) { a = _anchors[i]; break; }
        return a.ms + (index - a.sample) * 1000.0 / sampleRate;
    }
}
