using Avalonia.Threading;
using XStream.Core.Handheld;
using XStream.Core.Local;

namespace XStream.App.Services;

/// <summary>What's being played now: a stream, or a game installed on this computer.</summary>
public sealed record ActiveGame(string Key, string Title, RunningGame? Local = null);

/// <summary>
/// The quick menu's power limit and brightness, with per-game profiles. Watches what's being played (a stream from
/// Vexel, or an installed game, whoever started it): when a game starts its profile is applied, when it ends things go
/// back to the default (or to how they were). Every change made while a game is on is saved to that game's profile.
/// </summary>
public sealed class PowerService
{
    private readonly Func<IReadOnlyList<InstalledGame>> _installed;
    private readonly Func<IReadOnlyList<InstalledGame>> _apps;
    private readonly DispatcherTimer _timer;
    private ActiveGame? _stream, _local;
    private int? _brightnessBefore, _powerBefore;
    private int _scanning;
    private readonly object _brightnessGate = new();
    private int? _brightnessWanted;
    private bool _brightnessBusy;

    public PowerService(Func<IReadOnlyList<InstalledGame>> installed, Func<IReadOnlyList<InstalledGame>>? apps = null)
    {
        _installed = installed;
        _apps = apps ?? (() => []);
        Device = HandheldDevice.Current;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Scan());
    }

    public HandheldDevice? Device { get; }
    public IPowerLimit? Limit { get; private set; }
    public IBrightness? Brightness { get; private set; }
    public PowerProfiles Profiles { get; } = new();
    public bool Ready { get; private set; }
    /// <summary>The power limit Vexel set last (null: it hasn't).</summary>
    public int? Power { get; private set; }
    public int? BrightnessNow { get; private set; }
    public ActiveGame? Active => _stream ?? _local;
    /// <summary>Your games and added apps that are running now (the quick menu switches between them).</summary>
    public IReadOnlyList<RunningGame> Running { get; private set; } = [];
    public string? LastError { get; private set; }
    /// <summary>On the UI thread, when anything above changed.</summary>
    public event Action? Changed;

    /// <summary>Finds the controls (slow on Windows: WMI) in the background, then starts watching for games.</summary>
    public void Start()
    {
        Task.Run(() =>
        {
            var limit = PowerLimits.For(Device);
            var brightness = Brightness ?? XStream.Core.Handheld.Brightness.ForThisComputer();
            int? now = brightness?.Get();
            _ = limit?.State; // reads whether it's allowed (file permissions, sudo) off the UI thread
            Dispatcher.UIThread.Post(() =>
            {
                Limit = limit;
                Brightness = brightness;
                BrightnessNow = now;
                Ready = true;
                StreamLauncher.Trace($"Quick menu: {Device?.Name ?? "not a handheld"}; power {limit?.Method ?? "none"} ({limit?.State}); brightness {brightness?.Method ?? "none"}");
                // A default power limit you chose applies from the start.
                if (Profiles.Default.Power is { } p && Limit is { State: ControlState.Ready }) _ = ApplyPower(p);
                Changed?.Invoke();
            });
        });
        _timer.Start();
        Scan();
    }

    /// <summary>A stream started (key and title of what's streamed) or ended (null).</summary>
    public void SetStream(string? key, string? title)
    {
        var old = Active;
        _stream = key is null ? null : new ActiveGame(key, title ?? key);
        if (old?.Key != Active?.Key) Switched(old, Active);
    }

    private void Scan()
    {
        if (Interlocked.Exchange(ref _scanning, 1) == 1) return;
        var games = _installed();
        var apps = _apps();
        Task.Run(() =>
        {
            try
            {
                IReadOnlyList<RunningGame> all = games.Count + apps.Count == 0 ? [] : RunningGames.All(games, apps, StreamLauncher.Trace);
                var running = all.FirstOrDefault(r => r.Game.Store != LocalStore.App || !r.Game.Id.StartsWith("added:", StringComparison.Ordinal));
                Dispatcher.UIThread.Post(() =>
                {
                    var old = Active;
                    bool listChanged = !all.Select(r => (r.Game.Id, r.ProcessId)).SequenceEqual(Running.Select(r => (r.Game.Id, r.ProcessId)));
                    Running = all;
                    _local = running is null ? null : new ActiveGame("local:" + running.Game.Id, running.Game.Title, running);
                    if (old?.Key != Active?.Key) Switched(old, Active);
                    else if (listChanged) Changed?.Invoke();
                });
            }
            finally { Interlocked.Exchange(ref _scanning, 0); }
        });
    }

    private void Switched(ActiveGame? from, ActiveGame? to)
    {
        StreamLauncher.Trace($"Quick menu: now playing {to?.Key ?? "nothing"} (was {from?.Key ?? "nothing"})");
        if (from is null && to is not null) { _brightnessBefore = BrightnessNow; _powerBefore = Power; }
        // The new game's profile (with the default filling in); anything it doesn't set goes back to how it was before
        // any game (a power limit Vexel changed with nothing to go back to: the handheld's usual one).
        var want = Profiles.Effective(to?.Key);
        int? power = want.Power ?? (Power is not null ? _powerBefore ?? Limit?.Default : null);
        int? brightness = want.Brightness ?? _brightnessBefore;
        if (power is { } p && p != Power) _ = ApplyPower(p);
        if (brightness is { } b && b != BrightnessNow) ApplyBrightness(b);
        if (to is null) _brightnessBefore = _powerBefore = null;
        Changed?.Invoke();
    }

    /// <summary>The quick menu's slider: applies it and saves it to the game being played (or the default).</summary>
    public async Task SetPower(int value)
    {
        Profiles.Save(Active?.Key, Active?.Title, power: value);
        await ApplyPower(value);
    }

    public void SetBrightness(int value)
    {
        Profiles.Save(Active?.Key, Active?.Title, brightness: value);
        ApplyBrightness(value);
    }

    /// <summary>The game being played goes back to the default.</summary>
    public void ResetGame()
    {
        if (Active is not { } a) return;
        Profiles.Reset(a.Key);
        var d = Profiles.Default;
        if ((d.Power ?? _powerBefore ?? Limit?.Default) is { } p && Limit is not null) _ = ApplyPower(p);
        if ((d.Brightness ?? _brightnessBefore) is { } b) ApplyBrightness(b);
        Changed?.Invoke();
    }

    private async Task ApplyPower(int value)
    {
        if (Limit is not { } l || l.State == ControlState.Unavailable) return;
        Power = Math.Clamp(value, l.Min, l.Max);
        var err = await l.SetAsync(Power.Value);
        LastError = err;
        if (err is not null) StreamLauncher.Trace("Quick menu: power limit: " + err);
        Changed?.Invoke();
    }

    /// <summary>Brightness changes as fast as the slider moves; the slow ones (Windows' WMI) only send the latest.</summary>
    private void ApplyBrightness(int value)
    {
        if (Brightness is not { } b) return;
        BrightnessNow = value;
        lock (_brightnessGate)
        {
            _brightnessWanted = value;
            if (_brightnessBusy) return;
            _brightnessBusy = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                int v;
                lock (_brightnessGate)
                {
                    if (_brightnessWanted is not { } w) { _brightnessBusy = false; return; }
                    v = w;
                    _brightnessWanted = null;
                }
                if (b.Set(v) is { } err) { LastError = err; StreamLauncher.Trace("Quick menu: brightness: " + err); }
            }
        });
    }

    /// <summary>Re-reads the brightness (it may have been changed with the keys or the system's own slider).</summary>
    public void RefreshBrightness()
    {
        if (Brightness is not { } b || _brightnessBusy) return;
        Task.Run(() =>
        {
            if (b.Get() is { } v) Dispatcher.UIThread.Post(() => { if (!_brightnessBusy) { BrightnessNow = v; Changed?.Invoke(); } });
        });
    }

    public async Task<string?> SetUp()
    {
        if (Limit is null) return null;
        var err = await Limit.SetUpAsync();
        LastError = err;
        Changed?.Invoke();
        return err;
    }
}
