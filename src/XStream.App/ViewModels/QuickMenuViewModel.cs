using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Handheld;

namespace XStream.App.ViewModels;

/// <summary>Something running, in the quick menu's list: press it to switch to it.</summary>
public sealed class RunningItemViewModel(RunningGame running, bool playing, Avalonia.Media.Imaging.Bitmap? icon)
{
    public RunningGame Running { get; } = running;
    public string Title => Running.Game.Title;
    public bool IsPlaying { get; } = playing;
    public string Detail => IsPlaying ? "Playing" : Running.Game.Id.StartsWith("added:", StringComparison.Ordinal) ? "App" : "Running";
    public Avalonia.Media.Imaging.Bitmap? Icon { get; } = icon;
    public bool HasIcon => Icon is not null;
}

/// <summary>One of a row of choices (a resolution, a refresh rate, a colour): lit when it's the one in use.</summary>
public sealed class ChoiceItem(string label, string value, bool isOn, Avalonia.Media.IBrush? swatch = null, Avalonia.Media.IBrush? textBrush = null)
{
    /// <summary>Text colour on the swatch (a theme background's own), when it isn't the theme's.</summary>
    public Avalonia.Media.IBrush? TextBrush { get; } = textBrush;
    public string Label { get; } = label;
    public string Value { get; } = value;
    public bool IsOn { get; } = isOn;
    public Avalonia.Media.IBrush? Swatch { get; } = swatch;
    public bool HasSwatch => Swatch is not null;
}

/// <summary>
/// The quick menu, over everything (the Xbox button, both sticks pressed in, or a ROG Ally's Armoury Crate / Command
/// Center button): screen brightness and the handheld's power limit, saved to the game being played as you change them,
/// and a way back to that game. B closes it.
/// </summary>
public sealed partial class QuickMenuViewModel : ObservableObject
{
    private readonly PowerService _power;
    private readonly SettingsStore? _settings;
    private bool _syncing;
    private DispatcherTimer? _powerDebounce;

    public QuickMenuViewModel(PowerService power, SettingsStore? settings = null)
    {
        _power = power;
        _settings = settings;
        power.Changed += Sync;
        if (settings is not null) settings.Changed += s => Dispatcher.UIThread.Post(() =>
        {
            if (OemButton != s.HandheldButtonMenu) { _syncing = true; OemButton = s.HandheldButtonMenu; _syncing = false; }
            OnPropertyChanged(nameof(ButtonHint));
        });
        ButtonSetup = new ButtonSetupViewModel(settings, () => _power.Device) { AllowAccess = () => _power.SetUp() };
        // The saved choice, shown as it is: loading it isn't turning it on (that runs the setup).
        _syncing = true;
        OemButton = settings?.Current.HandheldButtonMenu ?? false;
        _syncing = false;
        Sync();
    }

    /// <summary>Handing the handheld's button to Vexel or back, step by step (shown over the menu).</summary>
    public ButtonSetupViewModel ButtonSetup { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowInWindow))] public partial bool IsOpen { get; set; }
    /// <summary>Open over a game, in the overlay window (not in Vexel's own window).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowInWindow))] public partial bool InOverlay { get; set; }
    /// <summary>Shown in Vexel's own window: open, and not over a game.</summary>
    public bool ShowInWindow => IsOpen && !InOverlay;

    // ---- Sections, down the rail (LB / RB move along it): Quick, Buttons, Performance, Display, Device, Wi-Fi, Power ----

    public static readonly string[] TabNames = ["Quick settings", "Buttons", "Performance", "Display", "Device", "Wi-Fi", "Power"];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsQuickTab), nameof(IsControlsTab), nameof(IsPerformanceTab), nameof(IsDisplayTab), nameof(IsDeviceTab), nameof(IsWifiPage), nameof(IsPowerTab), nameof(TabTitle))]
    public partial int Tab { get; set; }
    public bool IsQuickTab => Tab == 0;
    public bool IsControlsTab => Tab == 1;
    public bool IsPerformanceTab => Tab == 2;
    public bool IsDisplayTab => Tab == 3;
    public bool IsDeviceTab => Tab == 4;
    /// <summary>Wi-Fi: its own section, also reached by the signal by the battery.</summary>
    public const int WifiPage = 5;
    public bool IsWifiPage => Tab == WifiPage;
    /// <summary>Sleep, restart, shut down, lock, sign out, quit.</summary>
    public bool IsPowerTab => Tab == 6;
    public string TabTitle => TabNames[Math.Clamp(Tab, 0, TabNames.Length - 1)];
    /// <summary>Brightness or volume: the Quick section's sliders.</summary>
    public bool HasSliders => HasBrightness || HasVolume;
    public WifiViewModel Wifi { get; } = new();
    [RelayCommand] private void OpenWifi() => Tab = WifiPage;
    /// <summary>B: back out of the Wi-Fi page a step at a time. False: the menu closes.</summary>
    public bool Back()
    {
        if (ButtonSetup.IsOpen) { ButtonSetup.Close(); return true; }
        return IsWifiPage && Wifi.Back(); // a step back inside Wi-Fi; otherwise the menu closes
    }
    /// <summary>Changing the game's buttons, here and now (set by the shell).</summary>
    public PadChangesViewModel? Pad { get; set; }
    public bool HasControlsTab => TabHasAnything(1);
    partial void OnTabChanged(int value) => ShowPad();
    private void ShowPad() { Pad?.Show(IsOpen && IsControlsTab); Wifi.Show(IsOpen && IsWifiPage); }
    /// <summary>Tabs with nothing in them on this computer are skipped.</summary>
    private bool TabHasAnything(int t) => t switch
    {
        1 => Pad is not null && (HasGame || OverStream),
        2 => HasModes || HasPower || PowerUnavailable || HasCpuBoost || CanMaxFan || HasFrameLimit,
        3 => HasBrightness || HasSizes || HasRates || HasAfmf || HasRsr || DisplayHint is not null,
        4 => HasControllerMode || HasLights || HasOemButton || HasGameProfile,
        _ => true,
    };
    public bool HasPerformanceTab => TabHasAnything(2);
    public bool HasDisplayTab => TabHasAnything(3);
    public bool HasDeviceTab => TabHasAnything(4);

    [RelayCommand] private void SelectTab(string? t) { if (int.TryParse(t, out int i)) Tab = i; }

    /// <summary>LB / RB: the tab before or after (skipping empty ones).</summary>
    public void SwitchTab(int delta)
    {
        for (int i = 1; i <= TabNames.Length; i++)
        {
            int t = ((Tab + delta * i) % TabNames.Length + TabNames.Length) % TabNames.Length;
            if (TabHasAnything(t)) { Tab = t; return; }
        }
    }
    [ObservableProperty] public partial string? Message { get; set; }

    public string DeviceName => _power.Device?.Name ?? Home.LocalHomeSource.DeviceName;
    public bool HasGame => _power.Active is not null;
    public string GameTitle => _power.Active?.Title ?? "No game playing";
    public bool HasGameProfile => _power.Profiles.For(_power.Active?.Key) is not null;

    // ---- Which profile: the game's custom one, or the default ----

    private PowerProfile? GameProfile => _power.Profiles.For(_power.Active?.Key);
    public string ProfileKind => HasGameProfile ? "CUSTOM PROFILE" : "DEFAULT PROFILE";
    public string ProfileSummary => (_power.Active, GameProfile) switch
    {
        (null, _) => Describe(_power.Profiles.Default) is { Length: > 0 } d
            ? $"Your default: {d}. Used by every game without a custom profile. Changes here change it."
            : "Used by every game without a custom profile. Changes here change it.",
        (var a, null) => $"Change anything here and Vexel makes a custom profile for {a.Title}, remembered every time you play it.",
        (_, var g) => $"{Describe(g)}. Remembered for this game; anything else follows your default.",
    };
    public Avalonia.Media.IBrush ProfileBorder => HasGameProfile ? Brush("Accent") : Avalonia.Media.Brushes.Transparent;
    public Avalonia.Media.IBrush ProfileBadgeBackground => HasGameProfile ? Brush("AccentSoft") : Brush("Surface2");
    public Avalonia.Media.IBrush ProfileBadgeForeground => HasGameProfile ? Brush("Accent") : Brush("Muted");
    private static Avalonia.Media.IBrush Brush(string key) =>
        Avalonia.Application.Current?.TryGetResource(key, null, out var b) == true && b is Avalonia.Media.IBrush brush ? brush : Avalonia.Media.Brushes.Gray;

    /// <summary>"18 W · Performance · fan at full speed · brightness 70%": what a profile sets.</summary>
    private string Describe(PowerProfile p)
    {
        var parts = new List<string>();
        if (p.Power is { } w && _power.Limit is { } l) parts.Add("power limit " + l.Describe(w));
        if (p.Mode is { } m) parts.Add(XStream.Core.Handheld.Performance.ModeNames[Math.Clamp(m, 0, 2)]);
        if (p.FanMax is { } f) parts.Add(f ? "fan at full speed" : "fan automatic");
        if (p.Brightness is { } b) parts.Add($"brightness {b}%");
        if (p.Resolution is { } r && DisplayMode.ParseKey(r) is { } size) parts.Add($"{size.W}×{size.H}");
        if (p.RefreshRate is { } hz) parts.Add($"{hz} Hz");
        if (p.Volume is { } v) parts.Add($"volume {v}%");
        if (p.CpuBoost is { } cb) parts.Add(cb ? "CPU boost on" : "CPU boost off");
        if (p.FrameGeneration is { } fg) parts.Add(fg ? "Fluid Motion Frames on" : "Fluid Motion Frames off");
        if (p.SuperResolution is { } sr) parts.Add(sr ? "RSR on" : "RSR off");
        if (p.FrameLimit is { } fl) parts.Add(fl > 0 ? $"{fl} fps limit" : "no fps limit");
        if (p.Stats is { } st && st != "off") parts.Add(st == "full" ? "full stats" : "small stats");
        if (p.Controller is { } ctl) parts.Add("controller " + ctl);
        if (p.Lights is { } l2) parts.Add(l2 == "off" ? "lights off" : $"lights {XStream.Core.Handheld.Lighting.Swatches.FirstOrDefault(x => x.Color == l2).Name?.ToLowerInvariant() ?? l2}");
        var text = string.Join(" · ", parts);
        return text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : "";
    }

    /// <summary>Marks a control this game's custom profile sets ("custom · ").</summary>
    private const string CustomMark = "custom · ";
    public string BrightnessCustom => GameProfile?.Brightness is not null ? CustomMark : "";
    public string ModeCustom => GameProfile?.Mode is not null ? CustomMark : "";
    public string PowerCustom => GameProfile?.Power is not null ? CustomMark : "";
    public string FanCustom => GameProfile?.FanMax is not null ? "  · custom" : "";
    public string VolumeCustom => GameProfile?.Volume is not null ? CustomMark : "";
    public string ResolutionCustom => GameProfile?.Resolution is not null ? CustomMark : "";
    public string RateCustom => GameProfile?.RefreshRate is not null ? CustomMark : "";
    public string CpuBoostCustom => GameProfile?.CpuBoost is not null ? "  · custom" : "";
    public string LightsCustom => GameProfile?.Lights is not null ? "· custom" : "";

    /// <summary>After a change: the profile card and the marks.</summary>
    private void ProfileChanged()
    {
        foreach (var n in new[] { nameof(HasGameProfile), nameof(ProfileKind), nameof(ProfileSummary), nameof(ProfileBorder), nameof(ProfileBadgeBackground),
                                  nameof(ProfileBadgeForeground), nameof(BrightnessCustom), nameof(ModeCustom), nameof(PowerCustom), nameof(FanCustom),
                                  nameof(VolumeCustom), nameof(ResolutionCustom), nameof(RateCustom), nameof(CpuBoostCustom), nameof(LightsCustom),
                                  nameof(ControllerCustom), nameof(ControllerText), nameof(AfmfCustom), nameof(RsrCustom),
                                  nameof(FrameLimitCustom), nameof(FrameLimitText), nameof(ControllerShort), nameof(ControllerIsDesktop),
                                  nameof(HasDeviceTab), nameof(StatsText) })
            OnPropertyChanged(n);
    }
    public bool CanBackToGame => _power.Active?.Local is not null;

    /// <summary>Your games and apps that are running: one press switches to it.</summary>
    public System.Collections.ObjectModel.ObservableCollection<RunningItemViewModel> Running { get; } = [];
    public bool HasRunning => Running.Count > 0;
    private readonly Dictionary<string, Avalonia.Media.Imaging.Bitmap?> _icons = [];
    /// <summary>Set by the app: brings it to the front.</summary>
    public Action<RunningGame>? SwitchTo { get; set; }

    [RelayCommand]
    private void Switch(RunningItemViewModel? item)
    {
        if (item is null) return;
        IsOpen = false;
        SwitchTo?.Invoke(item.Running);
    }

    private void SyncRunning()
    {
        var want = _power.Running;
        if (want.Select(r => r.Game.Id).SequenceEqual(Running.Select(r => r.Running.Game.Id))
            && Running.FirstOrDefault(r => r.IsPlaying)?.Running.Game.Id == _power.Active?.Local?.Game.Id) return;
        Running.Clear();
        foreach (var r in want) Running.Add(new RunningItemViewModel(r, _power.Active?.Local?.Game.Id == r.Game.Id, Icon(r.Game.ArtPath)));
        OnPropertyChanged(nameof(HasRunning));
    }

    private Avalonia.Media.Imaging.Bitmap? Icon(string? path)
    {
        if (path is null) return null;
        if (_icons.TryGetValue(path, out var b)) return b;
        try { using var f = File.OpenRead(path); b = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(f, 96); } catch { b = null; }
        return _icons[path] = b;
    }

    public bool HasBrightness => _power.Brightness is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BrightnessText))] public partial double Brightness { get; set; } = 50;
    public string BrightnessText => $"{(int)Math.Round(Brightness)}%";
    partial void OnBrightnessChanged(double value)
    {
        if (_syncing || !IsOpen) return;
        _power.SetBrightness((int)Math.Round(value));
        ProfileChanged();
    }

    public bool HasPower => _power.Limit is { State: not ControlState.Unavailable };
    public bool PowerReady => _power.Limit is { State: ControlState.Ready };
    public bool PowerNeedsSetup => _power.Limit is { State: ControlState.NeedsSetup };
    public bool PowerUnavailable => _power.Limit is { State: ControlState.Unavailable };
    public string PowerLabel => _power.Limit?.StepNames is null ? "Power limit (TDP)" : "Power mode";
    public string? PowerHint => _power.Limit?.Hint;
    public bool HasPowerHint => !string.IsNullOrEmpty(PowerHint);
    public double PowerMin => _power.Limit?.Min ?? 0;
    public double PowerMax => _power.Limit?.Max ?? 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PowerText))] public partial double Power { get; set; }
    public string PowerText => _power.Limit is { } l ? l.Describe((int)Math.Round(Power)) : "";
    partial void OnPowerChanged(double value)
    {
        if (_syncing || !IsOpen || !PowerReady) return;
        // Some ways are slow (Windows' admin helper): set it once the slider stops.
        _powerDebounce?.Stop();
        _powerDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, async (s, _) =>
        {
            ((DispatcherTimer)s!).Stop();
            await _power.SetPower((int)Math.Round(Power));
            Message = _power.LastError;
            ProfileChanged();
        });
        _powerDebounce.Start();
    }

    // ---- The performance display over games ----

    public bool HasStats => Views.OverlayWindow.Supported && PerfStats.Supported;
    public bool StatsOn => _power.Stats != "off";
    public string StatsText => _power.Stats switch { "small" => "Small", "full" => "Full", _ => "Off" };
    [RelayCommand]
    private async Task NextStats()
    {
        // Not AMD, on Windows: the frame rate needs Vexel's helper, so Windows asks (once a run, when you choose Full).
        if (_power.Stats == "small" && OperatingSystem.IsWindows() && _power.Amd is null && !ElevatedHelper.Running && await ElevatedHelper.StartAsync() is not null)
            Message = "Without permission, the frame rate isn't shown. The rest is.";
        _power.SetStats(_power.Stats switch { "off" => "small", "small" => "full", _ => "off" });
        OnPropertyChanged(nameof(StatsText));
        OnPropertyChanged(nameof(StatsOn));
        ProfileChanged();
    }

    // ---- Performance mode and fan ----

    public bool HasModes => _power.Performance is { HasModes: true, State: not ControlState.Unavailable };
    public bool CanMaxFan => _power.Performance is { CanMaxFan: true, State: not ControlState.Unavailable };
    public bool PerformanceReady => _power.Performance is { State: ControlState.Ready };
    public bool PerformanceNeedsSetup => _power.Performance is { State: ControlState.NeedsSetup } && !PowerNeedsSetup;
    public string? PerformanceHint => _power.Performance?.Hint;
    public bool HasPerformanceHint => PerformanceReady && !string.IsNullOrEmpty(PerformanceHint);
    public bool IsQuiet => _power.Mode == XStream.Core.Handheld.Performance.Quiet;
    public bool IsBalanced => _power.Mode == XStream.Core.Handheld.Performance.Balanced;
    public bool IsFast => _power.Mode == XStream.Core.Handheld.Performance.Fast;
    public string ModeText => _power.Mode is { } m ? XStream.Core.Handheld.Performance.ModeNames[m]
        : _power.Performance is { ModeReplacesLimit: true } && _power.Power is not null ? "Custom" : "";

    [RelayCommand]
    private async Task SetMode(string? mode)
    {
        if (!int.TryParse(mode, out int m) || !PerformanceReady) return;
        await _power.SetMode(m);
        Message = _power.LastError;
        ProfileChanged();
    }

    [ObservableProperty] public partial bool FanMax { get; set; }
    partial void OnFanMaxChanged(bool value)
    {
        if (_syncing || !IsOpen || !PerformanceReady) return;
        _ = SetFanAsync(value);
    }

    private async Task SetFanAsync(bool value)
    {
        await _power.SetFan(value);
        Message = _power.LastError;
        ProfileChanged();
    }

    // ---- Display: resolution and refresh rate ----

    public bool HasDisplay => _power.Display is not null;
    public bool DisplayReady => _power.Display is { Unavailable: null } && _power.DisplayNow is not null;
    public string? DisplayHint => _power.Display?.Unavailable;
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> Sizes { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> Rates { get; } = [];
    public bool HasSizes => Sizes.Count > 1;
    public bool HasRates => Rates.Count > 1;
    public string ResolutionText => _power.DisplayNow?.Size ?? "";
    public string RateText => _power.DisplayNow is { } d ? $"{d.Hz} Hz" : "";

    [RelayCommand]
    private async Task SetResolution(string? key)
    {
        if (DisplayMode.ParseKey(key) is not { } size) return;
        await _power.SetResolution(size.W, size.H);
        Message = _power.LastError;
        ProfileChanged();
    }

    [RelayCommand]
    private async Task SetRate(string? hz)
    {
        if (!int.TryParse(hz, out int h)) return;
        await _power.SetRefreshRate(h);
        Message = _power.LastError;
        ProfileChanged();
    }

    private void SyncDisplay()
    {
        var now = _power.DisplayNow;
        var modes = _power.DisplayModes;
        Replace(Sizes, now is null ? [] : XStream.Core.Handheld.Display.Sizes(modes, now)
            .Select(s => new ChoiceItem($"{s.W}×{s.H}", $"{s.W}x{s.H}", s.W == now.Width && s.H == now.Height)));
        Replace(Rates, now is null ? [] : XStream.Core.Handheld.Display.Rates(modes, now.Width, now.Height)
            .Select(h => new ChoiceItem($"{h} Hz", h.ToString(), h == now.Hz)));
        OnPropertyChanged(nameof(HasSizes));
        OnPropertyChanged(nameof(HasRates));
    }

    private static void Replace(System.Collections.ObjectModel.ObservableCollection<ChoiceItem> list, IEnumerable<ChoiceItem> items)
    {
        var want = items.ToList();
        if (want.Select(i => (i.Value, i.IsOn)).SequenceEqual(list.Select(i => (i.Value, i.IsOn)))) return;
        list.Clear();
        foreach (var i in want) list.Add(i);
    }

    // ---- Sound ----

    public bool HasVolume => _power.Volume is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VolumeText))] public partial double Volume { get; set; } = 50;
    public string VolumeText => $"{(int)Math.Round(Volume)}%";
    partial void OnVolumeChanged(double value)
    {
        if (_syncing || !IsOpen) return;
        _power.SetVolume((int)Math.Round(value));
        ProfileChanged();
    }

    /// <summary>The stream under it (set by the shell), for its own buttons here.</summary>
    public StreamViewModel? Stream { get; set; }
    public NotificationsViewModel? Notifications { get; set; }
    public bool OverStream => InOverlay && Stream is { IsStreaming: true };
    /// <summary>Over a game or stream: the ways into the rest of Vexel (a guest's stream can't be put aside).</summary>
    public bool ShowPlaces => InOverlay && Stream is not { IsStreaming: true, IsGuest: true };
    public Action<string>? StreamCommand { get; set; }
    public Action<string>? GoTo { get; set; }
    [RelayCommand] private void Tell(string? command) { if (command is not null) StreamCommand?.Invoke(command); }
    [RelayCommand] private void Place(string? where) { if (where is not null) GoTo?.Invoke(where); }
    public bool Sounds { get => _settings?.Current.UiSounds ?? true; set { _settings?.Update(s => s with { UiSounds = value }); OnPropertyChanged(); } }

    /// <summary>The voice party: mute and invites from here too, over a game (set by the shell).</summary>
    public PartyViewModel? Party { get; set; }
    public bool HasMic => _power.MicMuted is not null;
    [ObservableProperty] public partial bool MicMuted { get; set; }
    partial void OnMicMutedChanged(bool value)
    {
        if (_syncing || !IsOpen) return;
        _power.SetMicMuted(value);
    }

    // ---- CPU boost ----

    public bool HasCpuBoost => _power.CpuBoost is not null && _power.CpuBoostOn is not null;
    public bool CpuBoostReady => _power.CpuBoost is { State: ControlState.Ready };
    [ObservableProperty] public partial bool CpuBoost { get; set; }
    partial void OnCpuBoostChanged(bool value)
    {
        if (_syncing || !IsOpen || !CpuBoostReady) return;
        _ = Run(_power.SetCpuBoost(value));
    }

    // ---- Lights ----

    public bool HasLights => _power.Lighting is not null;
    /// <summary>"On" / "Off" under a tile.</summary>
    public static readonly Avalonia.Data.Converters.FuncValueConverter<bool, string> OnOff = new(v => v ? "On" : "Off");
    /// <summary>The "off" swatch gets a slash.</summary>
    public static readonly Avalonia.Data.Converters.FuncValueConverter<string?, bool> IsOff = new(v => v == "off");
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> Swatches { get; } = [];

    [RelayCommand]
    private Task SetLights(string? color) => color is null ? Task.CompletedTask : Run(_power.SetLights(color));

    private void SyncLights()
    {
        Replace(Swatches, XStream.Core.Handheld.Lighting.Swatches.Select(sw => new ChoiceItem(sw.Name, sw.Color, sw.Color == _power.LightsNow,
            sw.Color == "off" ? Avalonia.Media.Brushes.Transparent : Avalonia.Media.SolidColorBrush.Parse(sw.Color))));
    }

    private async Task Run(Task change)
    {
        await change;
        Message = _power.LastError;
        ProfileChanged();
    }

    // ---- AMD graphics (Windows with AMD's driver) ----

    public bool HasAmd => _power.HasAfmf || _power.HasRsr || _power.HasFrameLimit;
    public bool HasAfmf => _power.HasAfmf;
    public bool HasRsr => _power.HasRsr;
    public bool HasFrameLimit => _power.HasFrameLimit;
    [ObservableProperty] public partial bool Afmf { get; set; }
    [ObservableProperty] public partial bool Rsr { get; set; }
    partial void OnAfmfChanged(bool value) { if (!_syncing && IsOpen) _ = Run(_power.SetFrameGeneration(value)); }
    partial void OnRsrChanged(bool value) { if (!_syncing && IsOpen) _ = Run(_power.SetSuperResolution(value)); }
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> FrameLimits { get; } = [];
    public string AfmfCustom => GameProfile?.FrameGeneration is not null ? "  · custom" : "";
    public string RsrCustom => GameProfile?.SuperResolution is not null ? "  · custom" : "";
    public string FrameLimitCustom => GameProfile?.FrameLimit is not null ? CustomMark : "";
    public string FrameLimitText => _power.FrameLimitNow > 0 ? $"{_power.FrameLimitNow} fps" : "No limit";

    [RelayCommand]
    private Task SetFrameLimit(string? fps) => int.TryParse(fps, out int f) ? Run(_power.SetFrameLimit(f)) : Task.CompletedTask;

    private void SyncAmd()
    {
        // Off, 30, 40, 60, and the screen's own rate when it's higher.
        var rates = new List<int> { 0, 30, 40, 60 };
        if (_power.DisplayNow is { Hz: > 60 } d) rates.Add(d.Hz);
        Replace(FrameLimits, rates.Select(r => new ChoiceItem(r == 0 ? "Off" : r.ToString(), r.ToString(), r == _power.FrameLimitNow)));
    }

    // ---- Controller mode (ROG Ally) ----

    public bool HasControllerMode => _power.HasControllerMode;
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> ControllerModes { get; } = [];
    public string ControllerCustom => GameProfile?.Controller is not null ? CustomMark : "";
    public string ControllerText => (_power.ControllerChoice, _power.ControllerNow) switch
    {
        (null, _) => "As it is",
        (XStream.Core.Handheld.ControllerMode.Auto, { } now) => $"Auto: {(now == XStream.Core.Handheld.ControllerMode.Desktop ? "desktop" : "gamepad")} now",
        ({ } c, _) => XStream.Core.Handheld.ControllerMode.Choices.First(x => x.Value == c).Name,
    };

    /// <summary>The Quick tab's controller tile: Gamepad → Auto → Desktop → Gamepad.</summary>
    [RelayCommand]
    private Task CycleController()
    {
        var order = XStream.Core.Handheld.ControllerMode.Choices.Select(c => c.Value).ToList();
        int i = _power.ControllerChoice is { } c ? order.IndexOf(c) : -1;
        return Run(_power.SetController(order[(i + 1) % order.Count]));
    }
    public string ControllerShort => _power.ControllerChoice is { } c ? XStream.Core.Handheld.ControllerMode.Choices.First(x => x.Value == c).Name : "As it is";
    public bool ControllerIsDesktop => _power.ControllerNow == XStream.Core.Handheld.ControllerMode.Desktop;

    [RelayCommand]
    private Task SetController(string? mode) => mode is null ? Task.CompletedTask : Run(_power.SetController(mode));

    private void SyncController() =>
        Replace(ControllerModes, XStream.Core.Handheld.ControllerMode.Choices.Select(c => new ChoiceItem(c.Name, c.Value, c.Value == _power.ControllerChoice)));

    // ---- Shortcuts (Command Center's): screenshot, keyboard, task manager, desktop ----

    public bool HasKeyboard => XStream.Core.Handheld.Shortcuts.Has(XStream.Core.Handheld.Shortcuts.Kind.Keyboard);
    /// <summary>Set by the app: Vexel out of the way (minimised), for the desktop and screenshots.</summary>
    public Action? StepAside { get; set; }

    [RelayCommand]
    private async Task Screenshot()
    {
        IsOpen = false;
        // What's behind Vexel: the game if there is one, else Vexel steps aside.
        if (_power.Active is { } a && ReturnToGame is not null) ReturnToGame(a);
        await Task.Delay(700);
        var err = await Task.Run(XStream.Core.Handheld.Shortcuts.Screenshot);
        if (err is not null) { Message = err; StreamLauncher.Trace("Quick menu: screenshot: " + err); }
    }

    [RelayCommand]
    private async Task Keyboard()
    {
        IsOpen = false;
        Message = await Task.Run(XStream.Core.Handheld.Shortcuts.Keyboard);
    }

    [RelayCommand]
    private async Task TaskManager()
    {
        IsOpen = false;
        Message = await Task.Run(XStream.Core.Handheld.Shortcuts.TaskManager);
    }

    [RelayCommand]
    private void Desktop()
    {
        IsOpen = false;
        if (OperatingSystem.IsWindows()) XStream.Core.Handheld.Shortcuts.Desktop();
        else StepAside?.Invoke();
    }

    [RelayCommand]
    private async Task OpenSettings(string? which)
    {
        var kind = which switch
        {
            "bluetooth" => XStream.Core.Handheld.Shortcuts.Kind.Bluetooth,
            "system" => XStream.Core.Handheld.Shortcuts.Kind.SystemSettings,
            _ => XStream.Core.Handheld.Shortcuts.Kind.Wifi,
        };
        bool overGame = InOverlay;
        IsOpen = false;
        if (!overGame && !OperatingSystem.IsMacOS()) StepAside?.Invoke(); // full screen, Vexel would cover it
        var err = await Task.Run(() => XStream.Core.Handheld.Shortcuts.Settings(kind));
        if (err is not null) { Message = err; StreamLauncher.Trace("Quick menu: " + err); }
    }
    public string SystemSettingsName => XStream.Core.Handheld.Shortcuts.SystemSettingsName;
    public bool HasWifiSettings => XStream.Core.Handheld.Shortcuts.Has(XStream.Core.Handheld.Shortcuts.Kind.Wifi);

    // ---- Power: sleep, lock, sign out, restart, shut down, and quitting Vexel ----

    public bool HasSignOut => SystemPower.Has(SystemPower.Kind.SignOut);
    public string SignOutName => SystemPower.SignOutName;
    /// <summary>Set by the app: put things back before the computer goes (the gaming boost, a controller left as a mouse).</summary>
    public Action? BeforePowerOff { get; set; }
    /// <summary>Set by the app: quit Vexel (ending a stream cleanly first).</summary>
    public Action? QuitVexel { get; set; }

    /// <summary>Restart, shut down, sign out and quit ask for a second press first (a stray A press shouldn't lose a game).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RestartState), nameof(ShutDownState), nameof(SignOutState), nameof(QuitState),
        nameof(ConfirmingRestart), nameof(ConfirmingShutDown), nameof(ConfirmingSignOut), nameof(ConfirmingQuit))]
    public partial string? Confirming { get; set; }
    private DispatcherTimer? _confirmTimer;
    public bool ConfirmingRestart => Confirming == "restart";
    public bool ConfirmingShutDown => Confirming == "shutdown";
    public bool ConfirmingSignOut => Confirming == "signout";
    public bool ConfirmingQuit => Confirming == "quit";
    private const string Again = "Press again";
    public string RestartState => ConfirmingRestart ? Again : "The computer";
    public string ShutDownState => ConfirmingShutDown ? Again : "Turn it off";
    public string SignOutState => ConfirmingSignOut ? Again : "Your account";
    public string QuitState => ConfirmingQuit ? Again : "Close the app";

    [RelayCommand]
    private async Task PowerAction(string? which)
    {
        SystemPower.Kind? kind = which switch
        {
            "sleep" => SystemPower.Kind.Sleep, "lock" => SystemPower.Kind.Lock, "signout" => SystemPower.Kind.SignOut,
            "restart" => SystemPower.Kind.Restart, "shutdown" => SystemPower.Kind.ShutDown, _ => null,
        };
        bool risky = which is "restart" or "shutdown" or "signout" or "quit";
        if (risky && Confirming != which)
        {
            Confirming = which;
            Message = which switch
            {
                "quit" => "Press again to quit Vexel.",
                "signout" => $"Press again to {SignOutName.ToLowerInvariant()}. Unsaved work in other apps may be lost.",
                _ => $"Press again to {(which == "restart" ? "restart" : "shut down")}. Unsaved work in other apps may be lost.",
            };
            _confirmTimer?.Stop();
            _confirmTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (t, _) =>
            {
                ((DispatcherTimer)t!).Stop();
                if (Confirming == which) { Confirming = null; Message = null; }
            });
            _confirmTimer.Start();
            return;
        }
        Confirming = null;
        Message = null;
        IsOpen = false;
        if (which == "quit") { QuitVexel?.Invoke(); return; }
        if (kind is not { } k) return;
        StreamLauncher.Trace($"Quick menu: {which}");
        if (k is SystemPower.Kind.Restart or SystemPower.Kind.ShutDown or SystemPower.Kind.SignOut) BeforePowerOff?.Invoke();
        var err = await Task.Run(() => SystemPower.Do(k));
        if (err is not null) { Message = err; StreamLauncher.Trace("Quick menu: " + err); }
    }

    // ---- Header: the time and the battery ----

    [ObservableProperty] public partial string Clock { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBattery), nameof(BatteryText), nameof(BatteryLow))]
    public partial (int Percent, bool Charging)? Battery { get; set; }
    public bool HasBattery => Battery is not null;
    public string BatteryText => Battery is { } b ? $"{b.Percent}%" : "";
    public bool BatteryCharging => Battery is { Charging: true };
    public bool BatteryLow => Battery is { Percent: <= 20, Charging: false };
    /// <summary>The battery's fill (0-1), for the little gauge.</summary>
    public double BatteryFill => Battery is { } b ? Math.Clamp(b.Percent / 100.0, 0.06, 1) : 0;
    public double BatteryFillWidth => 18 * BatteryFill;
    private DispatcherTimer? _headerTimer;

    private void TickHeader()
    {
        if (!IsWifiPage) _ = Wifi.Refresh();
        Clock = DateTime.Now.ToString("t", System.Globalization.CultureInfo.CurrentCulture);
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BATTERY") is { } demo && int.TryParse(demo.TrimEnd('+'), out int pct))
            Battery = (pct, demo.EndsWith('+'));
        else _ = Task.Run(SystemPower.Battery).ContinueWith(t => Dispatcher.UIThread.Post(() => Battery = t.Result), TaskScheduler.Default);
    }
    partial void OnBatteryChanged((int Percent, bool Charging)? value)
    {
        OnPropertyChanged(nameof(BatteryCharging));
        OnPropertyChanged(nameof(BatteryFill));
        OnPropertyChanged(nameof(BatteryFillWidth));
    }

    /// <summary>When it was last opened (a hold that follows straight after a press closes it again).</summary>
    public long OpenedAt { get; private set; }

    // ---- The handheld's own button ----

    /// <summary>Does this handheld have its own button Vexel can answer (ROG Ally)?</summary>
    public bool HasOemButton => HandheldButtons.Supported(_power.Device);
    public string OemButtonName => _power.Device?.Maker switch { HandheldMaker.Asus => "Armoury Crate button", HandheldMaker.Lenovo => "Legion buttons", HandheldMaker.Msi => "Claw buttons", _ => "handheld's own button" };

    /// <summary>The handheld's own buttons open this menu instead of the maker's app (a choice; off by default).</summary>
    [ObservableProperty] public partial bool OemButton { get; set; }
    partial void OnOemButtonChanged(bool value)
    {
        OnPropertyChanged(nameof(ButtonHint));
        if (_syncing) return;
        ButtonSetup.Start(value);
    }

    /// <summary>Run the button's setup again (it shows each step: where it stops is what's wrong).</summary>
    [RelayCommand] private void CheckOemButton() => ButtonSetup.Start(true);

    /// <summary>Short states for the Quick tab's tiles.</summary>
    public string PowerShort => _power.Limit is { State: ControlState.Ready } l ? l.Describe((int)Math.Round(Power)) : "";
    public string ModeShort => ModeText.Length > 0 ? ModeText : "—";

    public bool HasAnything => HasBrightness || _power.Limit is not null || _power.Performance is not null || HasVolume || HasDisplay;
    public string ButtonHint =>
        _power.Device?.Maker == HandheldMaker.Asus && OemButton ? "Press Armoury Crate, Command Center or Xbox for this; hold for the app switcher."
        : _power.Device?.Maker == HandheldMaker.Valve ? "Both sticks in opens this while Vexel is in front (in games, Steam's ••• menu)."
        : "Press the Xbox button, or both sticks in, for this; hold Xbox for the app switcher.";

    public void Open()
    {
        Message = _power.LastError;
        _power.RefreshBrightness();
        Sync();
        Confirming = null;
        OpenedAt = Environment.TickCount64;
        TickHeader();
        _headerTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (_, _) => { if (IsOpen) TickHeader(); });
        _headerTimer.Start();
        IsOpen = true;
        foreach (var n in new[] { nameof(HasControlsTab), nameof(OverStream), nameof(ShowPlaces), nameof(Sounds) }) OnPropertyChanged(n);
        if (InOverlay || IsWifiPage || !TabHasAnything(Tab)) Tab = 0;
    }

    partial void OnIsOpenChanged(bool value)
    {
        ShowPad();
        if (value) return;
        _headerTimer?.Stop();
        Confirming = null;
    }

    [RelayCommand] public void Close() => IsOpen = false;

    [RelayCommand]
    private async Task SetUp()
    {
        Message = "Waiting for permission…";
        var err = await _power.SetUp();
        Message = err ?? "Done. Vexel can change it now.";
        Sync();
    }

    [RelayCommand]
    private void ResetGame()
    {
        _power.ResetGame();
        Message = $"{GameTitle} uses the default profile again.";
        ProfileChanged();
    }

    /// <summary>Set by the app: puts the game back in front (or steps aside where Vexel can't).</summary>
    public Action<ActiveGame>? ReturnToGame { get; set; }

    [RelayCommand]
    private void BackToGame()
    {
        if (_power.Active is not { } a) return;
        IsOpen = false;
        ReturnToGame?.Invoke(a);
    }

    private void Sync()
    {
        _syncing = true;
        try
        {
            // The slider's range first, so setting the value isn't clamped to the old one.
            foreach (var name in new[]
                     {
                         nameof(DeviceName), nameof(HasGame), nameof(GameTitle), nameof(CanBackToGame),
                         nameof(HasBrightness), nameof(HasSliders), nameof(HasPower), nameof(PowerReady), nameof(PowerNeedsSetup), nameof(PowerUnavailable),
                         nameof(PowerLabel), nameof(PowerHint), nameof(HasPowerHint), nameof(PowerMin), nameof(PowerMax),
                         nameof(HasAnything), nameof(ButtonHint), nameof(HasModes), nameof(CanMaxFan), nameof(PerformanceReady),
                         nameof(PerformanceNeedsSetup), nameof(PerformanceHint), nameof(HasPerformanceHint), nameof(IsQuiet), nameof(IsBalanced),
                         nameof(IsFast), nameof(ModeText), nameof(HasOemButton), nameof(OemButtonName),
                         nameof(HasDisplay), nameof(DisplayReady), nameof(DisplayHint), nameof(ResolutionText), nameof(RateText),
                         nameof(HasControlsTab), nameof(HasPerformanceTab), nameof(HasDisplayTab), nameof(HasDeviceTab), nameof(PowerShort), nameof(ModeShort),
                         nameof(HasControllerMode), nameof(HasAmd), nameof(HasAfmf), nameof(HasRsr), nameof(HasFrameLimit), nameof(HasVolume), nameof(HasMic), nameof(HasCpuBoost), nameof(CpuBoostReady), nameof(HasLights), nameof(HasKeyboard),
                         nameof(HasWifiSettings), nameof(HasSignOut),
                     })
                OnPropertyChanged(name);
            if (_power.BrightnessNow is { } b) Brightness = b;
            FanMax = _power.FanMax;
            if (_power.VolumeNow is { } v) Volume = v;
            MicMuted = _power.MicMuted ?? false;
            CpuBoost = _power.CpuBoostOn ?? true;
            Afmf = _power.AfmfOn;
            Rsr = _power.RsrOn;
            if (_power.Limit is { } l) Power = Math.Clamp(_power.Power ?? _power.Profiles.Effective(_power.Active?.Key).Power ?? l.Default, l.Min, l.Max);
            OnPropertyChanged(nameof(PowerText));
        }
        finally { _syncing = false; }
        ProfileChanged();
        SyncDisplay();
        SyncLights();
        SyncController();
        SyncAmd();
        SyncRunning();
    }
}
