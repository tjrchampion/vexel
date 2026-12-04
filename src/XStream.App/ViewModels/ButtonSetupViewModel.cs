using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Handheld;

namespace XStream.App.ViewModels;

public enum SetupState { Waiting, Working, Asking, Done, Failed, Skipped }

/// <summary>One line of the button setup: what it does, and how that went.</summary>
public sealed partial class SetupStep(string title) : ObservableObject
{
    public string Title { get; } = title;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsWaiting), nameof(IsWorking), nameof(IsDone), nameof(IsFailed), nameof(IsSkipped))]
    public partial SetupState State { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasDetail))] public partial string Detail { get; set; } = "";
    public bool HasDetail => Detail.Length > 0;
    public bool IsWaiting => State == SetupState.Waiting;
    public bool IsWorking => State is SetupState.Working or SetupState.Asking;
    public bool IsDone => State == SetupState.Done;
    public bool IsFailed => State == SetupState.Failed;
    public bool IsSkipped => State == SetupState.Skipped;
}

/// <summary>
/// Handing the handheld's own button to Vexel, or back to its maker's app, as a short list of steps shown over quick
/// settings: find the controller, wake its buttons, (ROG Ally on Windows) pause Armoury Crate if you agree, then press
/// the button to check it arrives. Each step says what happened, so a button that doesn't work says where it stopped.
/// </summary>
public sealed partial class ButtonSetupViewModel : ObservableObject
{
    private readonly SettingsStore? _settings;
    private readonly Func<HandheldDevice?> _device;
    private TaskCompletionSource<bool>? _choice;
    private TaskCompletionSource<ButtonPress>? _press;
    private int _run;

    public ButtonSetupViewModel(SettingsStore? settings, Func<HandheldDevice?> device)
    {
        _settings = settings;
        _device = device;
    }

    /// <summary>Linux: the one-time setup (a password prompt) that lets Vexel open the controller. Null when it worked.</summary>
    public Func<Task<string?>>? AllowAccess { get; set; }

    public System.Collections.ObjectModel.ObservableCollection<SetupStep> Steps { get; } = [];
    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSummary))] public partial string Summary { get; set; } = "";
    public bool HasSummary => Summary.Length > 0;
    /// <summary>A step is waiting for an answer: pause Armoury Crate, or skip.</summary>
    [ObservableProperty] public partial bool Asking { get; set; }
    [ObservableProperty] public partial string AskYes { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CloseText))] public partial bool Finished { get; set; }
    public string CloseText => Finished ? "Done" : "Cancel";
    [ObservableProperty] public partial bool CanRetry { get; set; }
    [ObservableProperty] public partial bool CanAllowAccess { get; set; }
    /// <summary>The last step is waiting for the button (pressing it is the test, so it doesn't open or close the menu).</summary>
    public bool WantsPress => _press is { Task.IsCompleted: false };

    private string ButtonName => _device()?.Maker switch { HandheldMaker.Asus => "Armoury Crate button", HandheldMaker.Lenovo => "Legion L or R button", HandheldMaker.Msi => "Claw button", _ => "handheld's button" };
    private bool Asus => _device()?.Maker == HandheldMaker.Asus;

    /// <summary>A press while the last step waits for one: true when it was taken (the menu shouldn't answer it).</summary>
    public bool TakePress(ButtonPress p) => _press is { } t && !t.Task.IsCompleted && t.TrySetResult(p);

    /// <summary>Turn the button over to Vexel (<paramref name="on"/>) or back to the maker's app, showing the steps.</summary>
    public void Start(bool on) => _ = (on ? TakeOverAsync() : HandBackAsync());

    private SetupStep Add(string title) { var s = new SetupStep(title); Steps.Add(s); return s; }

    private int Begin(string title)
    {
        _choice?.TrySetResult(false);
        _press?.TrySetResult(ButtonPress.None);
        Steps.Clear();
        Title = title;
        Summary = "";
        Asking = Finished = CanRetry = CanAllowAccess = false;
        IsOpen = true;
        return ++_run;
    }

    private async Task TakeOverAsync()
    {
        int run = Begin($"Use the {ButtonName} for Vexel");
        bool windows = OperatingSystem.IsWindows();
        var find = Add("Find the controller");
        var wake = Asus && windows ? Add("Wake its buttons") : null;
        var helper = HandheldButtons.NeedsHelper ? Add("Start Vexel's helper") : null;
        var maker = Asus && windows && MakerServices.Present ? Add("Keep Armoury Crate from opening") : null;
        var test = Add($"Press the {ButtonName}");

        // The helper (MSI Claw on Windows): its buttons come through it, so it goes first.
        if (helper is not null)
        {
            helper.State = SetupState.Working;
            helper.Detail = "Windows asks for permission.";
            if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } no) { Fail(helper, no); return; }
            helper.State = SetupState.Done; helper.Detail = "";
        }

        find.State = SetupState.Working;
        _settings?.Update(s => s with { HandheldButtonMenu = true });
        HandheldButtons.Reopen();
        if (!await Until(() => HandheldButtons.Reading, 4000) || run != _run)
        {
            if (run != _run) return;
            Fail(find, OperatingSystem.IsLinux()
                ? "Vexel isn't allowed to open the controller yet. Allow it below (asks for your password once)."
                : "The controller didn't open. Turn the controller off and on in the maker's app, or restart, then try again.");
            CanAllowAccess = OperatingSystem.IsLinux() && AllowAccess is not null;
            return;
        }
        find.State = SetupState.Done;
        find.Detail = HandheldButtons.Interfaces > 0 ? $"{HandheldButtons.Interfaces} connection{(HandheldButtons.Interfaces == 1 ? "" : "s")} open" : "";

        if (wake is not null)
        {
            wake.State = HandheldButtons.Greeted ? SetupState.Done : SetupState.Skipped;
            wake.Detail = HandheldButtons.Greeted ? "" : "It didn't answer. The button may still work: the test below says.";
        }

        if (maker is not null)
        {
            if (MakerServices.Paused) { maker.State = SetupState.Done; maker.Detail = "Its background service is already paused."; }
            else
            {
                maker.State = SetupState.Asking;
                maker.Detail = "Pause Armoury Crate's background service while Vexel has the button. Windows asks for permission once. Turning this off starts it again as it was. Skip, and Armoury Crate may flash up for a moment before Vexel moves it aside.";
                AskYes = "Pause it";
                _choice = new();
                Asking = true;
                bool yes = await _choice.Task;
                Asking = false;
                if (run != _run) return;
                if (!yes) { maker.State = SetupState.Skipped; maker.Detail = "Armoury Crate may flash up for a moment; Vexel moves it aside."; }
                else
                {
                    maker.State = SetupState.Working;
                    maker.Detail = "Waiting for Windows' permission…";
                    if (await MakerServices.PauseAsync(StreamLauncher.Trace) is { } why) { maker.State = SetupState.Skipped; maker.Detail = "Not paused: " + why + " Armoury Crate may flash up; Vexel moves it aside."; }
                    else { maker.State = SetupState.Done; maker.Detail = "Paused. It starts again when you turn this off."; }
                }
            }
        }

        test.State = SetupState.Working;
        test.Detail = "Press it now.";
        _press = new();
        OnPropertyChanged(nameof(WantsPress));
        var got = await Task.WhenAny(_press.Task, Task.Delay(20_000));
        var press = got == _press.Task ? _press.Task.Result : ButtonPress.None;
        _press = null;
        OnPropertyChanged(nameof(WantsPress));
        if (run != _run) return;
        StreamLauncher.Trace($"Button setup: test press {(press == ButtonPress.None ? "didn't arrive" : press.ToString())}");
        if (press == ButtonPress.None)
        {
            Fail(test, "Nothing arrived in 20 seconds. Try again; if it still doesn't, send launcher.log from Vexel's logs folder.");
            return;
        }
        test.State = SetupState.Done;
        test.Detail = press == ButtonPress.Long ? "That was a hold (the app switcher). A short press opens this menu." : "It works.";
        Summary = $"Press the {ButtonName} to open quick settings. Hold it for the app switcher.";
        Finished = true;
    }

    private async Task HandBackAsync()
    {
        int run = Begin($"Give the {ButtonName} back");
        var give = Add("Stop answering the button");
        var maker = MakerServices.Paused ? Add("Start Armoury Crate again") : null;
        _settings?.Update(s => s with { HandheldButtonMenu = false });
        give.State = SetupState.Done;
        if (maker is not null)
        {
            maker.State = SetupState.Working;
            maker.Detail = "Waiting for Windows' permission…";
            if (await MakerServices.RestoreAsync(StreamLauncher.Trace) is { } why) { Fail(maker, why); return; }
            if (run != _run) return;
            maker.State = SetupState.Done;
            maker.Detail = "Its background service is back as it was.";
        }
        Summary = $"The {ButtonName} opens the maker's app again.";
        Finished = true;
        DispatcherTimer.RunOnce(() => { if (run == _run && Finished) IsOpen = false; }, TimeSpan.FromSeconds(maker is null ? 1.2 : 2.5));
    }

    private void Fail(SetupStep step, string why)
    {
        step.State = SetupState.Failed;
        step.Detail = why;
        foreach (var s in Steps.Where(s => s.State is SetupState.Waiting)) s.State = SetupState.Skipped;
        CanRetry = true;
        Finished = true;
        StreamLauncher.Trace($"Button setup: \"{step.Title}\" failed: {why}");
    }

    private static async Task<bool> Until(Func<bool> done, int ms)
    {
        for (int waited = 0; waited < ms; waited += 100) { if (done()) return true; await Task.Delay(100); }
        return done();
    }

    [RelayCommand] private void Yes() => _choice?.TrySetResult(true);
    [RelayCommand] private void Skip() => _choice?.TrySetResult(false);
    [RelayCommand] private void Retry() => Start(true);

    [RelayCommand]
    private async Task Allow()
    {
        if (AllowAccess is null) return;
        CanAllowAccess = false;
        Summary = "Waiting for permission…";
        if (await AllowAccess() is { } no) { Summary = no; CanAllowAccess = true; return; }
        Start(true);
    }

    /// <summary>XSTREAM_DEMO_BUTTONSETUP (testing): the steps at one point, for screenshots.</summary>
    public void Demo(string at)
    {
        Begin("Use the Armoury Crate button for Vexel");
        var find = Add("Find the controller"); find.State = SetupState.Done; find.Detail = "2 connections open";
        var wake = Add("Wake its buttons"); wake.State = SetupState.Done;
        var maker = Add("Keep Armoury Crate from opening");
        var test = Add("Press the Armoury Crate button");
        if (at == "asking")
        {
            maker.State = SetupState.Asking;
            maker.Detail = "Pause Armoury Crate's background service while Vexel has the button. Windows asks for permission once. Turning this off starts it again as it was. Skip, and Armoury Crate may flash up for a moment before Vexel moves it aside.";
            AskYes = "Pause it"; Asking = true;
            return;
        }
        maker.State = SetupState.Done; maker.Detail = "Paused. It starts again when you turn this off.";
        if (at == "testing") { test.State = SetupState.Working; test.Detail = "Press it now."; return; }
        if (at == "failed") { Fail(test, "Nothing arrived in 20 seconds. Try again; if it still doesn't, send launcher.log from Vexel's logs folder."); return; }
        test.State = SetupState.Done; test.Detail = "It works.";
        Summary = "Press the Armoury Crate button to open quick settings. Hold it for the app switcher.";
        Finished = true;
    }

    /// <summary>Close: B, or Done. Leaving part-way keeps what's done (the button stays Vexel's if it was found).</summary>
    [RelayCommand]
    public void Close()
    {
        _run++;
        _choice?.TrySetResult(false);
        _press?.TrySetResult(ButtonPress.None);
        IsOpen = false;
    }
}
