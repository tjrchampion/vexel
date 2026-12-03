using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Handheld;
using XStream.Core.Input;

namespace XStream.App.ViewModels;

/// <summary>
/// The microphone button: press Choose, hold the buttons you want (any, with back paddles), let go. The same one mutes or
/// talks in a voice party, in party chat and when playing together. In Settings and the party panel.
/// </summary>
public sealed partial class MicButtonViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly DispatcherTimer _timer;
    private MicCapture? _capture;
    private long _startedAt;
    private bool _syncing;

    public MicButtonViewModel(SettingsStore settings)
    {
        _settings = settings;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, (_, _) => Tick());
        _timer.Stop();
        settings.Changed += _ => Dispatcher.UIThread.Post(Sync);
        Sync();
    }

    /// <summary>The one chosen now.</summary>
    public MicTrigger Trigger { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ChooseText))] public partial bool Choosing { get; set; }
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNote))] public partial string Note { get; set; } = "";
    public bool HasNote => Note.Length > 0;
    [ObservableProperty] public partial bool HasOne { get; set; }
    public string ChooseText => Choosing ? "Cancel" : "Choose";
    [ObservableProperty] public partial bool PushToTalk { get; set; }
    partial void OnPushToTalkChanged(bool value) { if (!_syncing) _settings.Update(s => s with { PushToTalk = value }); }

    /// <summary>ROG Ally: M1 and M2 can't be seen until they're set to keys.</summary>
    public bool CanSetAlly => BackButtons.NeedsSetting;
    [ObservableProperty] public partial bool AllyButtons { get; set; }
    partial void OnAllyButtonsChanged(bool value)
    {
        if (_syncing) return;
        _settings.Update(s => s with { AllyBackButtons = value });
        _ = Set();
        async Task Set() { if (await BackButtons.SetAllyAsync(value) is { } err) Note = err; else Note = value ? "M1 and M2 are ready to choose." : ""; }
    }

    private void Sync()
    {
        var s = _settings.Current;
        _syncing = true;
        Trigger = MicTrigger.Parse(s.MicButton);
        HasOne = !Trigger.IsEmpty;
        if (!Choosing) Text = HasOne ? Trigger.Describe(BackButtons.Names) : "None";
        PushToTalk = s.PushToTalk;
        AllyButtons = s.AllyBackButtons;
        _syncing = false;
    }

    private bool _holds;

    [RelayCommand]
    private void Choose()
    {
        if (Choosing) { Stop(); return; }
        Note = "";
        _capture = new MicCapture();
        _startedAt = Environment.TickCount64;
        Choosing = true;
        Text = "Hold the buttons, then let go…";
        if (!_holds) { _holds = true; var other = GamepadNavigator.Hold; GamepadNavigator.Hold = () => Choosing || other?.Invoke() == true; }
        GamepadNavigator.Capturing = true;
        _timer.Start();
    }

    [RelayCommand]
    private void Clear() { Note = ""; _settings.Update(s => s with { MicButton = "" }); Sync(); }

    private void Tick()
    {
        if (_capture is not { } c) return;
        var t = GamepadNavigator.Latest is { } pad ? c.Sample(pad, GamepadNavigator.LatestPaddles) : c.KeyOnly;
        if (t is null) { if (Environment.TickCount64 - _startedAt > 12_000) Stop(); return; }
        var found = t.Value;
        // An Ally's M1 and M2 come as these keys too: they're the paddles.
        if (found.Paddles != 0 && found.Key is 108 or 109) found = found with { Key = -1 };
        if (found.Refused() is { } why) { Stop(); Note = why; return; }
        _settings.Update(s => s with { MicButton = found.ToText() });
        Stop();
    }

    /// <summary>A key in Vexel's window while choosing; true when it was used.</summary>
    public bool Key(int code, bool down)
    {
        if (_capture is not { } c) return false;
        if (code == 41) { if (down) Stop(); return true; } // Esc
        if (AllyButtons && code is 108 or 109) return true;
        if (down) c.KeyDown(code); else c.KeyUp();
        return true;
    }

    private void Stop()
    {
        _timer.Stop();
        _capture = null;
        Choosing = false;
        GamepadNavigator.Capturing = false;
        Sync();
    }
}
