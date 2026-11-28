using System.Collections.Concurrent;
using System.Diagnostics;
using XStream.Core.Audio;
using XStream.Core.Video;

namespace XStream.Core.Live;

public enum LiveState { Off, Connecting, Live, Reconnecting, Failed }

/// <summary>What the broadcast is doing, for the stream menu and the launcher.</summary>
public sealed record LiveStatus
{
    public LiveState State { get; init; }
    /// <summary>Since first going live (kept across reconnects).</summary>
    public TimeSpan Elapsed { get; init; }
    /// <summary>What's going up, in Mbps, over the last few seconds.</summary>
    public double Mbps { get; init; }
    /// <summary>A plain reason when it failed or is reconnecting ("The server didn't accept the stream key").</summary>
    public string? Problem { get; init; }
    /// <summary>Sound isn't going out (no AAC encoder on this system).</summary>
    public bool NoSound { get; init; }
}

public sealed record LiveOptions
{
    public required RtmpUrl Url { get; init; }
    public required string StreamKey { get; init; }
    public int AudioKbps { get; init; } = 160;
    /// <summary>Ask the console for a keyframe (called from the broadcast's thread).</summary>
    public Action? KeyframeNeeded { get; init; }
    public Action<string>? Log { get; init; }
    /// <summary>Clock for arrival times (ms). Default: a stopwatch.</summary>
    public Func<double>? Clock { get; init; }
    /// <summary>Keyframe every this many seconds: Twitch and YouTube both ask for 2.</summary>
    public double KeyframeSeconds { get; init; } = 2;
    public RtmpOptions Rtmp { get; init; } = new();
    /// <summary>Waits between reconnect attempts (the last repeats).</summary>
    public int[] RetryMs { get; init; } = [1000, 2000, 5000, 10_000];
    /// <summary>Give up after this many failed attempts in a row (about two minutes with the default waits).</summary>
    public int MaxAttempts { get; init; } = 14;
}

/// <summary>
/// "Go live": the console's H.264 frames and Opus sound, sent on to an RTMP(S) server as they arrive. Video is
/// passed through untouched (remuxed into FLV, no re-encoding). Sound is decoded from Opus and encoded to AAC,
/// which every site takes (see <see cref="IAacEncoder"/>). Timestamps come from <see cref="LiveTimeline"/>.
/// Frames are handed over from the stream's threads and sent from a thread of its own, so a slow upload never holds
/// up the game: if the backlog passes <see cref="MaxBacklogMs"/>, video is dropped up to the next keyframe.
/// Reconnects on its own when the connection drops; a rejected stream key ends it.
/// </summary>
public sealed class LiveBroadcast : IDisposable
{
    public const double MaxBacklogMs = 2000;

    private abstract record Item(double ArrivalMs);
    private sealed record VideoItem(byte[] AnnexB, bool Keyframe, uint Rtp, double ArrivalMs) : Item(ArrivalMs);
    private sealed record AudioItem(byte[] Opus, ushort Seq, double ArrivalMs) : Item(ArrivalMs);

    private readonly LiveOptions _o;
    private readonly BlockingCollection<Item> _queue = new(new ConcurrentQueue<Item>());
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Thread _thread;
    private readonly object _gate = new();
    private LiveStatus _status = new() { State = LiveState.Connecting };
    private Stopwatch? _liveFor;

    /// <summary>The status changed (state, reason). Called on the broadcast's thread.</summary>
    public event Action<LiveStatus>? Changed;
    public LiveStatus Status
    {
        get { lock (_gate) return _status with { Elapsed = _liveFor?.Elapsed ?? TimeSpan.Zero }; }
    }

    private double Now => _o.Clock?.Invoke() ?? _clock.Elapsed.TotalMilliseconds;

    public LiveBroadcast(LiveOptions options)
    {
        _o = options;
        _thread = new Thread(Run) { IsBackground = true, Name = "xstream-live" };
        _thread.Start();
    }

    /// <summary>One access unit from the console (Annex B), as it goes to the decoder.</summary>
    public void OnVideo(ReadOnlySpan<byte> annexB, bool keyframe, uint rtpTimestamp)
    {
        if (annexB.IsEmpty || !_accepting) return;
        Add(new VideoItem(annexB.ToArray(), keyframe, rtpTimestamp, Now));
    }

    /// <summary>One Opus packet of game sound and its RTP sequence number (gaps are filled in).</summary>
    public void OnAudio(byte[] opus, ushort seq)
    {
        if (opus.Length == 0 || !_accepting) return;
        Add(new AudioItem(opus, seq, Now));
    }

    // Only while connected: nothing piles up during a reconnect.
    private volatile bool _accepting;

    private void Add(Item item)
    {
        try { _queue.Add(item); } catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException) { }
    }

    private void Set(LiveStatus s)
    {
        lock (_gate)
        {
            if (s.State == LiveState.Live) _liveFor ??= Stopwatch.StartNew();
            _status = s;
        }
        try { Changed?.Invoke(Status); } catch { }
    }

    private void Log(string m) => _o.Log?.Invoke("Go live: " + m);

    private void Run()
    {
        int failures = 0;
        bool everLive = false;
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            Set(new LiveStatus { State = everLive ? LiveState.Reconnecting : LiveState.Connecting, Problem = _status.Problem });
            RtmpPublisher? pub = null;
            try
            {
                pub = RtmpPublisher.ConnectAsync(_o.Url, _o.StreamKey, _o.Rtmp with { Log = _o.Log }, ct).GetAwaiter().GetResult();
                Log($"publishing to {_o.Url.Host}");
                failures = 0;
                everLive = true;
                Stream(pub, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception e)
            {
                var problem = e is RtmpException ? e.Message : "The connection to the server dropped";
                Log($"{problem} ({e.GetType().Name}{(e.InnerException is { } inner ? ": " + inner.Message : "")})");
                // A rejected key won't start working by trying again; neither will a server that never answered.
                bool fatal = e is RtmpException { KeyProblem: true } && !everLive;
                if (fatal || ++failures >= _o.MaxAttempts)
                {
                    Set(new LiveStatus { State = LiveState.Failed, Problem = problem });
                    break;
                }
                Set(new LiveStatus { State = everLive ? LiveState.Reconnecting : LiveState.Connecting, Problem = problem });
                ct.WaitHandle.WaitOne(_o.RetryMs[Math.Min(failures - 1, _o.RetryMs.Length - 1)]);
            }
            finally
            {
                _accepting = false;
                if (pub is not null) try { pub.DisposeAsync().AsTask().Wait(3000); } catch { }
            }
        }
        if (ct.IsCancellationRequested) Set(new LiveStatus { State = LiveState.Off });
    }

    // One connection: from the first keyframe, every frame and sound packet until it fails or the broadcast stops.
    private void Stream(RtmpPublisher pub, CancellationToken ct)
    {
        var timeline = new LiveTimeline();
        using var aac = IAacEncoder.Create(_o.AudioKbps, out var noAac);
        if (aac is null) Log("no AAC encoder, so no sound on the stream (" + noAac + ")");
        else Log("sound: " + aac.Name);
        using var opus = aac is null ? null : IOpusDecoder.Create(48_000, 2);
        var pcm = new short[5760 * 2];
        _accepting = true;
        var packets = new List<byte[]>();
        long aacOut = 0;
        bool audioHeaderSent = false, dropping = false;
        int? lastSeq = null;
        int lastFrame = 960;
        byte[]? sps = null, pps = null;
        double lastKeyAsk = double.NegativeInfinity, lastKey = double.NegativeInfinity;
        long bytesAt = pub.BytesSent; double rateAt = Now, mbps = 0;
        bool announced = false;

        void AskKeyframe(double now) { if (now - lastKeyAsk >= 1000) { lastKeyAsk = now; _o.KeyframeNeeded?.Invoke(); } }
        AskKeyframe(Now);

        while (!ct.IsCancellationRequested)
        {
            if (pub.Completion.IsFaulted) throw pub.Completion.Exception!.InnerException!;
            if (pub.Completion.IsCompleted) throw new RtmpException("The server ended the stream");
            double now = Now;
            if (!_queue.TryTake(out var item, 100, ct)) item = null;

            // Keyframes every couple of seconds (the console only sends one when asked); while waiting for the first, every second.
            if (!timeline.Started || now - lastKey >= _o.KeyframeSeconds * 1000) AskKeyframe(now);
            if (now - rateAt >= 2000)
            {
                long b = pub.BytesSent;
                mbps = (b - bytesAt) * 8 / 1000.0 / (now - rateAt);
                bytesAt = b; rateAt = now;
                if (announced) Set(new LiveStatus { State = LiveState.Live, Mbps = mbps, NoSound = aac is null });
            }

            switch (item)
            {
                case VideoItem v:
                    if (v.Keyframe) lastKey = now;
                    // Falling behind (the upload can't keep up): skip to the next fresh keyframe.
                    if (now - v.ArrivalMs > MaxBacklogMs && !dropping)
                    {
                        dropping = true;
                        Log($"upload falling behind ({now - v.ArrivalMs:F0} ms queued): skipping to the next keyframe");
                        AskKeyframe(now);
                    }
                    if (dropping && !(v.Keyframe && now - v.ArrivalMs < MaxBacklogMs / 2)) break;
                    dropping = false;
                    if (!timeline.Started && !v.Keyframe) break;
                    if (v.Keyframe)
                    {
                        var (s, p) = Flv.ParameterSets(v.AnnexB);
                        if (s is not null && p is not null && (sps is null || !s.AsSpan().SequenceEqual(sps) || !p.AsSpan().SequenceEqual(pps)))
                        {
                            if (!timeline.Started)
                            {
                                var f = H264Format.Parse(s);
                                pub.SendMetadata(Flv.Metadata(f?.Width ?? 0, f?.Height ?? 0, 60, mbps * 1000, aac is not null));
                                if (f is not null) Log($"video {f.Width}x{f.Height} {f.ProfileName}");
                            }
                            sps = s; pps = p;
                            pub.SendVideo(Flv.AvcSequenceHeader(s, p), timeline.Started ? (uint)timeline.Video(v.Rtp, v.ArrivalMs) : 0);
                        }
                    }
                    if (sps is null) break; // can't start without the parameter sets
                    double ts = timeline.Video(v.Rtp, v.ArrivalMs);
                    if (Flv.AvcFrame(v.AnnexB, v.Keyframe) is { } body) pub.SendVideo(body, (uint)ts);
                    if (!announced)
                    {
                        announced = true;
                        Log("live");
                        Set(new LiveStatus { State = LiveState.Live, NoSound = aac is null });
                    }
                    break;

                case AudioItem a when aac is not null && opus is not null:
                    if (!timeline.Started) { lastSeq = a.Seq; break; }
                    // Lost packets: fill the gap with the decoder's concealment so the sound's clock stays whole.
                    int gap = lastSeq is { } ls ? (ushort)(a.Seq - ls) - 1 : 0;
                    lastSeq = a.Seq;
                    if (gap is < 0 or > 30000) break; // old or duplicate
                    for (int i = 0; i < Math.Min(gap, 10); i++) Feed(opus.Decode([], pcm, lastFrame, false), a.ArrivalMs);
                    int frame = Mp4Writer.OpusSamples(a.Opus);
                    if (frame > 0) lastFrame = frame;
                    Feed(opus.Decode(a.Opus, pcm, 5760, false), a.ArrivalMs);
                    break;
            }

            void Feed(int samples, double arrival)
            {
                if (samples <= 0 || !timeline.Audio(samples, arrival)) return;
                packets.Clear();
                aac!.Encode(pcm.AsSpan(0, samples * 2), packets);
                foreach (var pkt in packets)
                {
                    long first = aacOut++ * 1024 - aac.PrimingSamples;
                    if (first < 0) continue; // the encoder's lead-in
                    if (!audioHeaderSent) { audioHeaderSent = true; pub.SendAudio(Flv.AacSequenceHeader(Flv.AacConfig()), 0); }
                    pub.SendAudio(Flv.AacFrame(pkt), (uint)Math.Max(0, timeline.SampleMs(first)));
                }
            }
        }
    }

    /// <summary>Stop broadcasting (ends the stream on the server) and wait briefly for the thread.</summary>
    public void Dispose()
    {
        if (_cts.IsCancellationRequested) return;
        _accepting = false;
        _cts.Cancel();
        _thread.Join(5000);
        _queue.Dispose();
        _cts.Dispose();
    }
}
