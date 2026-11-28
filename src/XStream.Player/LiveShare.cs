using XStream.Core.Config;
using XStream.Core.Live;
using XStream.Core.Rtp;

namespace XStream.Player;

/// <summary>
/// "Go live" inside a stream: the stream menu's Go live / Stop live item, the console's bitrate cap while live, and the
/// <see cref="LiveBroadcast"/> itself. The stream feeds it every access unit and sound packet; it does nothing until
/// the broadcast starts. The status reaches the menu, the LIVE pill and (through <see cref="Changed"/>) the launcher.
/// </summary>
public sealed class LiveShare : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly StreamOverlay? _overlay;
    private readonly Action _requestKeyframe;
    private readonly Action<double?> _capChanged;
    private readonly Func<double> _streamMbps;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private volatile LiveBroadcast? _live;
    private LiveService _service;
    private DateTime _nextTick;
    private LiveState _lastState;

    /// <summary>Started, stopped, or its state changed (null: not live). For the launcher and Discord.</summary>
    public event Action<LiveStatus?, string>? Changed;

    public bool IsLive => _live is not null;

    /// <param name="capChanged">Cap the console's bitrate at this (kbps), or back to the setting (null).</param>
    /// <param name="streamMbps">The console stream's bitrate now (to warn when it's over the site's limit).</param>
    public LiveShare(Func<AppSettings> settings, StreamOverlay? overlay, Action requestKeyframe, Action<double?> capChanged,
        Func<double> streamMbps, Action<string> log)
    {
        _settings = settings;
        _overlay = overlay;
        _requestKeyframe = requestKeyframe;
        _capChanged = capChanged;
        _streamMbps = streamMbps;
        _log = log;
        if (overlay is not null) overlay.GoLiveToggled += Toggle;
    }

    public void Toggle() { if (_live is null) Start(); else Stop(); }

    /// <summary>Go live with the saved settings and key. Says what's missing instead if it can't.</summary>
    public void Start()
    {
        lock (_lock)
        {
            if (_live is not null) return;
            var s = _settings();
            var (url, problem) = LiveServices.Resolve(s.LiveService, s.LiveUrl);
            string key = StreamKeyStore.LoadFor(s.LiveService);
            if (url is null) { _overlay?.ShowToast(problem, 5000, ToastKind.Warn); return; }
            if (key.Length == 0) { _overlay?.ShowToast("Add your stream key in Settings > Go live", 5000, ToastKind.Warn); return; }
            _service = s.LiveService;
            string name = LiveServices.Name(s.LiveService);
            double? cap = LiveServices.CapMbps(s.LiveService, s.LiveCapBitrate, s.LiveMaxMbps);
            _capChanged(cap * 1000);
            double limit = LiveServices.LimitMbps(s.LiveService), now = _streamMbps();
            string toast = cap is { } c ? $"Going live on {name}. Your stream is capped at {c:0} Mbps while live"
                : limit > 0 && now > limit ? $"Going live on {name}. Your stream is {now:0} Mbps, {name} takes up to {limit:0}: turn on the cap in Settings"
                : $"Going live on {name}";
            _overlay?.ShowToast(toast, 5000, cap is null && limit > 0 && now > limit ? ToastKind.Warn : ToastKind.Good);
            _log($"Go live: starting ({name}{(cap is { } k ? $", capped at {k:0} Mbps" : ", no cap")})");
            var live = new LiveBroadcast(new LiveOptions { Url = url, StreamKey = key, KeyframeNeeded = _requestKeyframe, Log = _log });
            live.Changed += st => OnChanged(live, st);
            _lastState = LiveState.Off;
            _live = live;
        }
        Publish();
    }

    /// <summary>End the broadcast; the bitrate goes back to the setting.</summary>
    /// <param name="wait">Wait for the goodbye to the server (the stream is ending) instead of doing it in the background.</param>
    public void Stop(bool quiet = false, bool wait = false)
    {
        LiveBroadcast? live;
        lock (_lock) { live = _live; _live = null; }
        if (live is null) return;
        _capChanged(null);
        _overlay?.SetLive(null);
        if (!quiet) _overlay?.ShowToast("Live stream ended", 2500);
        _log($"Go live: stopped after {live.Status.Elapsed:hh\\:mm\\:ss}");
        Changed?.Invoke(null, "");
        // Saying goodbye to the server can take a moment: not on the window's thread.
        if (wait) live.Dispose(); else Task.Run(live.Dispose);
    }

    private void OnChanged(LiveBroadcast live, LiveStatus st)
    {
        if (live != _live) return;
        _overlay?.SetLive(st);
        if (st.State == LiveState.Failed)
        {
            lock (_lock) { if (_live == live) _live = null; }
            _capChanged(null);
            _overlay?.ShowToast("Couldn't go live: " + st.Problem, 7000, ToastKind.Bad);
            Changed?.Invoke(null, "");
            Task.Run(live.Dispose);
            return;
        }
        if (st.State == _lastState) return; // the menu has the numbers; the rest only cares about changes
        if (st.State == LiveState.Reconnecting && _lastState == LiveState.Live) _overlay?.ShowToast("Live stream dropped, reconnecting", 3000, ToastKind.Warn);
        if (st.State == LiveState.Live && _lastState == LiveState.Reconnecting) _overlay?.ShowToast("Live again", 2500);
        _lastState = st.State;
        Changed?.Invoke(st, LiveServices.Name(_service));
    }

    // The status with its clock, for the menu and the pill.
    private void Publish()
    {
        if (_live is { } l) _overlay?.SetLive(l.Status);
    }

    /// <summary>Call often (the window loop): refreshes the live clock once a second.</summary>
    public void Tick()
    {
        if (_live is null || DateTime.UtcNow < _nextTick) return;
        _nextTick = DateTime.UtcNow.AddSeconds(1);
        Publish();
    }

    /// <summary>Every access unit as it goes to the decoder.</summary>
    public void OnVideo(AccessUnit au) => _live?.OnVideo(au.Data, au.IsKeyframe, au.RtpTimestamp);

    /// <summary>Every Opus packet of game sound, with its RTP sequence number.</summary>
    public void OnAudio(byte[] payload, int seq) => _live?.OnAudio(payload, (ushort)seq);

    public void Dispose() => Stop(quiet: true, wait: true);
}
