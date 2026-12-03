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
    private int? _brightnessBefore, _powerBefore, _modeBefore;
    private bool _modeTouched; // Vexel changed the mode (so it's put back when no profile sets one)
    private int? _volumeBefore;
    private DisplayMode? _displayBefore;
    private bool _displayTouched; // Vexel changed the screen mode (so it's put back when no profile sets one)
    private bool? _boostBefore;
    private (bool Afmf, bool Rsr, int Limit)? _amdBefore;
    private int _scanning;
    private readonly object _brightnessGate = new();
    private int? _brightnessWanted;
    private bool _brightnessBusy;

    public PowerService(Func<IReadOnlyList<InstalledGame>> installed, Func<IReadOnlyList<InstalledGame>>? apps = null)
    {
        _installed = installed;
        _apps = apps ?? (() => []);
        Device = HandheldDevice.Current;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => { Scan(); _ = UpdateController(); });
    }

    public HandheldDevice? Device { get; }
    public IPowerLimit? Limit { get; private set; }
    public IBrightness? Brightness { get; private set; }
    /// <summary>Performance mode and fan (null: this computer has neither).</summary>
    public IPerformance? Performance { get; private set; }
    /// <summary>The mode now (null: not known, or the power limit's custom mode).</summary>
    public int? Mode { get; private set; }
    public bool FanMax { get; private set; }
    /// <summary>Volume and microphone, screen modes, CPU boost and the lights (each null where this computer hasn't one).</summary>
    public IVolume? Volume { get; private set; }
    public IDisplayModes? Display { get; private set; }
    public ICpuBoost? CpuBoost { get; private set; }
    public ILighting? Lighting { get; private set; }
    public int? VolumeNow { get; private set; }
    public bool? MicMuted { get; private set; }
    public DisplayMode? DisplayNow { get; private set; }
    public IReadOnlyList<DisplayMode> DisplayModes { get; private set; } = [];
    public bool? CpuBoostOn { get; private set; }
    public string? LightsNow { get; private set; }
    /// <summary>AMD's driver settings (Windows with AMD graphics; null elsewhere), and what they are now.</summary>
    public AmdGraphics? Amd { get; private set; }
    public bool HasAfmf { get; private set; }
    public bool HasRsr { get; private set; }
    public bool HasFrameLimit { get; private set; }
    public bool AfmfOn { get; private set; }
    public bool RsrOn { get; private set; }
    /// <summary>Frames a second, 0 for no limit.</summary>
    public int FrameLimitNow { get; private set; }

    /// <summary>Can the controller mode be switched here (ROG Ally)?</summary>
    public bool HasControllerMode { get; } = XStream.Core.Handheld.ControllerMode.Supported(HandheldDevice.Current);
    /// <summary>The mode chosen (gamepad, desktop or auto; null: Vexel leaves it alone), and what the controller is in now.</summary>
    public string? ControllerChoice { get; private set; }
    public string? ControllerNow { get; private set; }
    /// <summary>Set by the app: is Vexel's window in front (Auto keeps the gamepad for Vexel's own menus)?</summary>
    public Func<bool>? VexelInFront { get; set; }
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
            var perf = XStream.Core.Handheld.Performance.For(Device);
            int? mode = perf?.HasModes == true ? perf.Current : null;
            _ = perf?.State;
            var volume = XStream.Core.Handheld.Volume.ForThisComputer();
            int? volumeNow = volume?.Get();
            bool? mic = volume?.MicMuted();
            var display = XStream.Core.Handheld.Display.ForThisComputer();
            var displayNow = display?.Current();
            var modes = display?.Modes() ?? [];
            // The mode in use is always one of them (macOS leaves its scaled modes out of the list).
            if (displayNow is not null && !modes.Contains(displayNow)) modes = [.. modes, displayNow];
            var boost = XStream.Core.Handheld.CpuBoost.ForThisComputer();
            bool? boostOn = boost?.Get();
            _ = boost?.State;
            var lights = XStream.Core.Handheld.Lighting.For(Device);
            _ = lights?.State;
            var amd = AmdGraphics.Open(StreamLauncher.Trace);
            bool hasAfmf = amd?.HasFrameGeneration ?? false, hasRsr = amd?.HasSuperResolution ?? false, hasLimit = amd?.HasFrameLimit ?? false;
            bool afmf = hasAfmf && amd!.FrameGeneration, rsr = hasRsr && amd!.SuperResolution;
            int fpsLimit = hasLimit ? amd!.FrameLimit ?? 0 : 0;
            var brightness = Brightness ?? XStream.Core.Handheld.Brightness.ForThisComputer();
            int? now = brightness?.Get();
            _ = limit?.State; // reads whether it's allowed (file permissions, sudo) off the UI thread
            Dispatcher.UIThread.Post(() =>
            {
                Limit = limit;
                Performance = perf;
                Mode = mode;
                Volume = volume; VolumeNow = volumeNow; MicMuted = mic;
                Display = display; DisplayNow = displayNow; DisplayModes = modes;
                CpuBoost = boost; CpuBoostOn = boostOn;
                Lighting = lights;
                Amd = amd; HasAfmf = hasAfmf; HasRsr = hasRsr; HasFrameLimit = hasLimit; AfmfOn = afmf; RsrOn = rsr; FrameLimitNow = fpsLimit;
                // XSTREAM_DEMO_AMD=1 (testing): show AMD's settings without AMD's driver (they set nothing).
                if (amd is null && Environment.GetEnvironmentVariable("XSTREAM_DEMO_AMD") == "1") HasAfmf = HasRsr = HasFrameLimit = true;
                Brightness = brightness;
                BrightnessNow = now;
                Ready = true;
                StreamLauncher.Trace($"Quick menu: {Device?.Name ?? "not a handheld"}; power {limit?.Method ?? "none"} ({limit?.State}); brightness {brightness?.Method ?? "none"}; performance {perf?.Method ?? "none"} ({perf?.State}); volume {volume?.Method ?? "none"}; display {display?.Method ?? "none"} {displayNow}; CPU boost {boost?.Method ?? "none"}; lights {lights?.Method ?? "none"}; AMD {(amd is null ? "none" : $"AFMF {hasAfmf}, RSR {hasRsr}, limit {hasLimit}")}");
                // A default power limit you chose applies from the start.
                _ = ApplyProfile(Profiles.Default, null);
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
        if (from is null && to is not null)
        {
            _brightnessBefore = BrightnessNow; _powerBefore = Power; _modeBefore = Mode;
            _volumeBefore = VolumeNow; _displayBefore = DisplayNow; _boostBefore = CpuBoostOn;
            _amdBefore = Amd is null ? null : (AfmfOn, RsrOn, FrameLimitNow);
        }
        _ = ApplyProfile(Profiles.Effective(to?.Key), to?.Key);
        if (to is null) { _brightnessBefore = _powerBefore = _modeBefore = _volumeBefore = null; _displayBefore = null; _boostBefore = null; _amdBefore = null; }
        Changed?.Invoke();
    }

    /// <summary>
    /// A profile (the game's, with the default filling in); anything it doesn't set goes back to how it was before any
    /// game (something Vexel changed with nothing to go back to: the handheld's usual one, Balanced, the fan on auto).
    /// The mode goes first: a maker's mode sets its own power limits, which Vexel's limit then replaces.
    /// </summary>
    private async Task ApplyProfile(PowerProfile want, string? game)
    {
        int? mode = want.Mode ?? (_modeTouched ? _modeBefore ?? XStream.Core.Handheld.Performance.Balanced : null);
        bool modeChanged = mode is { } m && m != Mode;
        if (modeChanged) await ApplyMode(mode!.Value);
        if (game is null && want.Mode is null) _modeTouched = false; // back to how it was: nothing to undo any more
        bool fan = want.FanMax ?? false;
        if (fan != FanMax && Performance is { CanMaxFan: true }) await ApplyFan(fan);
        // A maker's mode the game picked itself wins over a power limit inherited from the default.
        bool modeOwnsLimit = Performance is { ModeReplacesLimit: true } && Profiles.For(game)?.Mode is not null && Profiles.For(game)?.Power is null;
        int? power = modeOwnsLimit ? null : want.Power ?? (Power is not null ? _powerBefore ?? Limit?.Default : null);
        if (power is { } p && (p != Power || modeChanged && Performance is { ModeReplacesLimit: false })) await ApplyPower(p);
        int? brightness = want.Brightness ?? _brightnessBefore;
        if (brightness is { } b && b != BrightnessNow) ApplyBrightness(b);
        int? volume = want.Volume ?? _volumeBefore;
        if (volume is { } v && v != VolumeNow) ApplyVolume(v);
        bool? boost = want.CpuBoost ?? _boostBefore;
        if (boost is { } on && on != CpuBoostOn) await ApplyCpuBoost(on);
        if (want.Lights is { } lights && lights != LightsNow) await ApplyLights(lights);
        if (Amd is not null || HasAfmf) // (HasAfmf without Amd: the XSTREAM_DEMO_AMD preview)
        {
            bool afmf = want.FrameGeneration ?? _amdBefore?.Afmf ?? AfmfOn;
            bool rsr = want.SuperResolution ?? _amdBefore?.Rsr ?? RsrOn;
            int limit = want.FrameLimit ?? _amdBefore?.Limit ?? FrameLimitNow;
            if (HasAfmf && afmf != AfmfOn) await ApplyAmd(() => Amd?.SetFrameGeneration(afmf), () => AfmfOn = afmf);
            if (HasRsr && rsr != RsrOn) await ApplyAmd(() => Amd?.SetSuperResolution(rsr), () => RsrOn = rsr);
            if (HasFrameLimit && limit != FrameLimitNow) await ApplyAmd(() => Amd?.SetFrameLimit(limit > 0 ? limit : null), () => FrameLimitNow = limit);
        }
        // The controller mode: the profile's; with none, a controller Vexel made a mouse goes back to a gamepad.
        ControllerChoice = want.Controller;
        if (ControllerChoice is not null) await UpdateController();
        else if (ControllerNow == XStream.Core.Handheld.ControllerMode.Desktop && await XStream.Core.Handheld.ControllerMode.SetAsync(XStream.Core.Handheld.ControllerMode.Gamepad) is null)
            ControllerNow = XStream.Core.Handheld.ControllerMode.Gamepad;
        // The screen: the profile's size and rate, the rest as it was before the game.
        if (DisplayNow is { } now && (want.Resolution is not null || want.RefreshRate is not null || _displayTouched))
        {
            var size = DisplayMode.ParseKey(want.Resolution) ?? (_displayBefore is { } db ? (db.Width, db.Height) : (now.Width, now.Height));
            int hz = want.RefreshRate ?? _displayBefore?.Hz ?? now.Hz;
            if (Pick(size.W, size.H, hz) is { } target && target != now) await ApplyDisplay(target);
        }
        if (game is null && want.Resolution is null && want.RefreshRate is null) _displayTouched = false;
    }

    /// <summary>The mode for this size closest to the rate wanted (null: the size isn't offered).</summary>
    private DisplayMode? Pick(int w, int h, int hz)
    {
        var rates = DisplayModes.Where(m => m.Width == w && m.Height == h).ToList();
        return rates.Count == 0 ? null : rates.OrderBy(m => Math.Abs(m.Hz - hz)).First();
    }

    // ---- Volume, screen, CPU boost, lights: set from the quick menu, saved like the rest ----

    public void SetVolume(int value)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { Volume = value });
        ApplyVolume(value);
    }

    /// <summary>The microphone isn't part of a profile: muting is for now, not for a game.</summary>
    public void SetMicMuted(bool muted)
    {
        if (Volume is not { } v) return;
        MicMuted = muted;
        Task.Run(() => { if (v.SetMicMuted(muted) is { } e) { LastError = e; StreamLauncher.Trace("Quick menu: microphone: " + e); } });
        Changed?.Invoke();
    }

    public async Task SetResolution(int width, int height)
    {
        if (DisplayNow is not { } now || Pick(width, height, now.Hz) is not { } target) return;
        Profiles.Change(Active?.Key, Active?.Title, p => p with { Resolution = target.Key });
        await ApplyDisplay(target);
    }

    public async Task SetRefreshRate(int hz)
    {
        if (DisplayNow is not { } now || Pick(now.Width, now.Height, hz) is not { } target) return;
        Profiles.Change(Active?.Key, Active?.Title, p => p with { RefreshRate = target.Hz });
        await ApplyDisplay(target);
    }

    public async Task SetCpuBoost(bool on)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { CpuBoost = on });
        await ApplyCpuBoost(on);
    }

    public async Task SetFrameGeneration(bool on)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { FrameGeneration = on });
        await ApplyAmd(() => Amd?.SetFrameGeneration(on), () => AfmfOn = on);
    }

    public async Task SetSuperResolution(bool on)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { SuperResolution = on });
        await ApplyAmd(() => Amd?.SetSuperResolution(on), () => RsrOn = on);
    }

    public async Task SetFrameLimit(int fps)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { FrameLimit = fps });
        await ApplyAmd(() => Amd?.SetFrameLimit(fps > 0 ? fps : null), () => FrameLimitNow = fps);
    }

    private async Task ApplyAmd(Func<string?> set, Action done)
    {
        var err = await Task.Run(set);
        LastError = err;
        if (err is null) done();
        else StreamLauncher.Trace("Quick menu: AMD: " + err);
        Changed?.Invoke();
    }

    public async Task SetController(string mode)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { Controller = mode });
        ControllerChoice = mode;
        await UpdateController();
    }

    /// <summary>
    /// Puts the controller in the mode chosen; Auto is worked out again whenever a game starts or ends and when Vexel
    /// comes to the front or goes behind (the app calls this then too).
    /// </summary>
    public async Task UpdateController()
    {
        if (!HasControllerMode || ControllerChoice is not { } choice) return;
        string want = XStream.Core.Handheld.ControllerMode.Resolve(choice, Active is not null, VexelInFront?.Invoke() ?? true);
        if (want == ControllerNow) return;
        ControllerNow = want;
        var err = await XStream.Core.Handheld.ControllerMode.SetAsync(want);
        if (err is not null) { LastError = err; ControllerNow = null; StreamLauncher.Trace("Quick menu: controller mode: " + err); }
        else StreamLauncher.Trace($"Quick menu: controller mode {want} ({choice})");
        Changed?.Invoke();
    }

    /// <summary>Vexel is closing: a controller Vexel left as a mouse goes back to being a gamepad.</summary>
    public void LeavingVexel()
    {
        if (ControllerNow == XStream.Core.Handheld.ControllerMode.Desktop)
            XStream.Core.Handheld.ControllerMode.SetAsync(XStream.Core.Handheld.ControllerMode.Gamepad).Wait(2000);
    }

    /// <summary>The performance display for what's being played: "off", "small" or "full".</summary>
    public string Stats => Profiles.Effective(Active?.Key).Stats ?? "off";
    public void SetStats(string how)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { Stats = how });
        Changed?.Invoke();
    }

    public async Task SetLights(string color)
    {
        Profiles.Change(Active?.Key, Active?.Title, p => p with { Lights = color });
        await ApplyLights(color);
    }

    private readonly object _volumeGate = new();
    private int? _volumeWanted;
    private bool _volumeBusy;

    /// <summary>As fast as the slider moves; slow ways only send the latest.</summary>
    private void ApplyVolume(int value)
    {
        if (Volume is not { } vol) return;
        VolumeNow = value;
        lock (_volumeGate) { _volumeWanted = value; if (_volumeBusy) return; _volumeBusy = true; }
        Task.Run(() =>
        {
            while (true)
            {
                int v;
                lock (_volumeGate) { if (_volumeWanted is not { } w) { _volumeBusy = false; return; } v = w; _volumeWanted = null; }
                if (vol.Set(v) is { } err) { LastError = err; StreamLauncher.Trace("Quick menu: volume: " + err); }
            }
        });
    }

    private async Task ApplyDisplay(DisplayMode mode)
    {
        if (Display is not { Unavailable: null } d) return;
        var err = await Task.Run(() => d.Set(mode.Width, mode.Height, mode.Hz));
        LastError = err;
        if (err is null) { DisplayNow = mode; _displayTouched = true; }
        else StreamLauncher.Trace("Quick menu: display: " + err);
        Changed?.Invoke();
    }

    private async Task ApplyCpuBoost(bool on)
    {
        if (CpuBoost is not { State: not ControlState.Unavailable } b) return;
        CpuBoostOn = on;
        var err = await b.SetAsync(on);
        LastError = err;
        if (err is not null) StreamLauncher.Trace("Quick menu: CPU boost: " + err);
        Changed?.Invoke();
    }

    private async Task ApplyLights(string color)
    {
        if (Lighting is not { State: not ControlState.Unavailable } l) return;
        LightsNow = color;
        var err = await l.SetAsync(color);
        LastError = err;
        if (err is not null) StreamLauncher.Trace("Quick menu: lights: " + err);
        Changed?.Invoke();
    }

    /// <summary>The quick menu's slider: applies it and saves it to the game being played (or the default).</summary>
    public async Task SetPower(int value)
    {
        bool leavesMode = Performance is { ModeReplacesLimit: true };
        Profiles.Save(Active?.Key, Active?.Title, power: value, forgetMode: leavesMode);
        if (leavesMode) Mode = null; // the maker's custom mode
        await ApplyPower(value);
    }

    /// <summary>The quick menu's performance mode: applied and saved like the rest.</summary>
    public async Task SetMode(int mode)
    {
        bool replaces = Performance is { ModeReplacesLimit: true };
        Profiles.Save(Active?.Key, Active?.Title, mode: mode, forgetPower: replaces);
        if (replaces) Power = null;
        await ApplyMode(mode);
        // Elsewhere the mode and the power limit are separate: the limit you chose stays.
        if (!replaces && Power is { } p) await ApplyPower(p);
    }

    public async Task SetFan(bool max)
    {
        Profiles.Save(Active?.Key, Active?.Title, fanMax: max);
        await ApplyFan(max);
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
        _ = ApplyProfile(Profiles.Effective(null), null);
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

    private async Task ApplyMode(int mode)
    {
        if (Performance is not { HasModes: true } perf || perf.State == ControlState.Unavailable) return;
        Mode = Math.Clamp(mode, 0, 2);
        _modeTouched = true;
        var err = await perf.SetModeAsync(Mode.Value);
        LastError = err;
        if (err is not null) StreamLauncher.Trace("Quick menu: performance mode: " + err);
        Changed?.Invoke();
    }

    private async Task ApplyFan(bool max)
    {
        if (Performance is not { CanMaxFan: true } perf || perf.State == ControlState.Unavailable) return;
        FanMax = max;
        var err = await perf.SetFanAsync(max);
        LastError = err;
        if (err is not null) StreamLauncher.Trace("Quick menu: fan: " + err);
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

    /// <summary>Re-reads brightness, volume, microphone and the screen (they may have been changed elsewhere).</summary>
    public void RefreshBrightness()
    {
        var b = Brightness; var vol = Volume; var d = Display;
        Task.Run(() =>
        {
            int? bv = _brightnessBusy ? null : b?.Get();
            int? vv = _volumeBusy ? null : vol?.Get();
            bool? mic = vol?.MicMuted();
            var mode = d?.Current();
            Dispatcher.UIThread.Post(() =>
            {
                if (bv is { } x && !_brightnessBusy) BrightnessNow = x;
                if (vv is { } y && !_volumeBusy) VolumeNow = y;
                if (mic is not null) MicMuted = mic;
                if (mode is not null) DisplayNow = mode;
                Changed?.Invoke();
            });
        });
    }

    public async Task<string?> SetUp()
    {
        if (Limit is null && Performance is null) return null;
        // One setup covers them all (the same admin helper on Windows, the same permissions script on Linux).
        var err = Limit is { State: ControlState.NeedsSetup } ? await Limit.SetUpAsync()
            : Performance is { State: ControlState.NeedsSetup } ? await Performance.SetUpAsync()
            : CpuBoost is { State: ControlState.NeedsSetup } ? await CpuBoost.SetUpAsync()
            : Lighting is { State: ControlState.NeedsSetup } ? await Lighting.SetUpAsync() : null;
        LastError = err;
        Changed?.Invoke();
        return err;
    }
}
