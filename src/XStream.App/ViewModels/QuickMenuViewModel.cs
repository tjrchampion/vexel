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

/// <summary>
/// The quick menu, over everything (the Xbox button, both sticks pressed in, or a ROG Ally's Armoury Crate / Command
/// Center button): screen brightness and the handheld's power limit, saved to the game being played as you change them,
/// and a way back to that game. B closes it.
/// </summary>
public sealed partial class QuickMenuViewModel : ObservableObject
{
    private readonly PowerService _power;
    private bool _syncing;
    private DispatcherTimer? _powerDebounce;

    public QuickMenuViewModel(PowerService power)
    {
        _power = power;
        power.Changed += Sync;
        Sync();
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string? Message { get; set; }

    public string DeviceName => _power.Device?.Name ?? Home.LocalHomeSource.DeviceName;
    public bool HasGame => _power.Active is not null;
    public string GameTitle => _power.Active?.Title ?? "";
    public string SavingText => _power.Active is { } a ? $"Changes are saved for {a.Title}" : "Changes are your default, for when no game is on";
    public bool HasGameProfile => _power.Profiles.For(_power.Active?.Key) is not null;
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
        OnPropertyChanged(nameof(HasGameProfile));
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
            OnPropertyChanged(nameof(HasGameProfile));
        });
        _powerDebounce.Start();
    }

    public bool HasAnything => HasBrightness || _power.Limit is not null;
    public string ButtonHint =>
        _power.Device?.Maker == HandheldMaker.Asus ? "Open this with the Armoury Crate or Command Center button, the Xbox button, or both sticks pressed in."
        : _power.Device?.Maker == HandheldMaker.Valve ? "Open this with both sticks pressed in while Vexel is in front. In a game, Steam's ••• menu has its own."
        : "Open this with the Xbox button, or both sticks pressed in.";

    public void Open()
    {
        Message = _power.LastError;
        _power.RefreshBrightness();
        Sync();
        IsOpen = true;
    }

    [RelayCommand] public void Close() => IsOpen = false;

    [RelayCommand]
    private async Task SetUp()
    {
        Message = "Waiting for permission…";
        var err = await _power.SetUp();
        Message = err ?? "Done. The power limit can be changed now.";
        Sync();
    }

    [RelayCommand]
    private void ResetGame()
    {
        _power.ResetGame();
        Message = $"{GameTitle} uses your default again.";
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
                         nameof(DeviceName), nameof(HasGame), nameof(GameTitle), nameof(SavingText), nameof(HasGameProfile), nameof(CanBackToGame),
                         nameof(HasBrightness), nameof(HasPower), nameof(PowerReady), nameof(PowerNeedsSetup), nameof(PowerUnavailable),
                         nameof(PowerLabel), nameof(PowerHint), nameof(HasPowerHint), nameof(PowerMin), nameof(PowerMax),
                         nameof(HasAnything), nameof(ButtonHint),
                     })
                OnPropertyChanged(name);
            if (_power.BrightnessNow is { } b) Brightness = b;
            if (_power.Limit is { } l) Power = Math.Clamp(_power.Power ?? _power.Profiles.Effective(_power.Active?.Key).Power ?? l.Default, l.Min, l.Max);
            OnPropertyChanged(nameof(PowerText));
        }
        finally { _syncing = false; }
        SyncRunning();
    }
}
