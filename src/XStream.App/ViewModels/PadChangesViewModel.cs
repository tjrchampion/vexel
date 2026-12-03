using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>One changed button: what it is, what it does, and how (turbo, toggle).</summary>
public sealed class PadChange(string from, string to, ButtonMode mode)
{
    public string From { get; } = from;
    public string To { get; } = to;
    public ButtonMode Mode { get; } = mode;
    public string FromText => PadChangesViewModel.Say(From);
    public string ToText => To.Length == 0 ? PadChangesViewModel.Say(From) : To == "None" ? "Nothing" : PadChangesViewModel.Say(To);
    public string ModeText => Mode switch { ButtonMode.Turbo => "Turbo", ButtonMode.Toggle => "Toggle", _ => "Normal" };
    public bool CanMode => !From.StartsWith("Paddle", StringComparison.Ordinal);
}

/// <summary>
/// Changing a game's buttons while it's being played, from quick settings: press the button, press what it should do, done.
/// Saved to the game and in use straight away, so it's tried by closing the menu. A live line shows what each press becomes.
/// </summary>
public sealed partial class PadChangesViewModel : ObservableObject
{
    private enum Step { None, From, To }
    private const int WaitMs = 6000;
    private readonly SettingsStore _settings;
    private readonly DispatcherTimer _timer;
    private Step _step;
    private string _from = "";
    private bool _armed;
    private long _until;
    private GamepadButtons _shown;
    private byte _shownPaddles;

    public PadChangesViewModel(SettingsStore settings)
    {
        _settings = settings;
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) => Tick();
        settings.Changed += _ => Dispatcher.UIThread.Post(Sync);
        var other = GamepadNavigator.Hold;
        GamepadNavigator.Hold = () => Choosing || other?.Invoke() == true;
    }

    /// <summary>Set by the shell: the game being played (its key and name; "" for all games), and why its buttons can't be changed (null: they can).</summary>
    public Func<(string Key, string Name)>? Game { get; set; }
    public Func<string, ControllerProfile, string?>? Unavailable { get; set; }
    /// <summary>Set by the shell: the controller as it really is for a moment (a ROG Ally's own layout stands aside).</summary>
    public Action<bool>? Plain { get; set; }

    public ObservableCollection<PadChange> Changes { get; } = [];
    public bool HasChanges => Changes.Count > 0;
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))] public partial string Problem { get; set; } = "";
    public bool HasProblem => Problem.Length > 0;
    /// <summary>Waiting for a press.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Resting), nameof(ChoosingFrom), nameof(ChoosingTo))] public partial bool Choosing { get; set; }
    public bool Resting => !Choosing;
    public bool ChoosingFrom => Choosing && _step == Step.From;
    public bool ChoosingTo => Choosing && _step == Step.To;
    [ObservableProperty] public partial string Prompt { get; set; } = "";
    /// <summary>"A → B": what the last press became.</summary>
    [ObservableProperty] public partial string Live { get; set; } = "Press any button to see what it does.";
    private (string Key, string Name) _game = ("", "");

    /// <summary>The tab's on show, or not.</summary>
    public void Show(bool on)
    {
        if (on == _timer.IsEnabled) return;
        if (!on) { Stop(); _timer.Stop(); Plain?.Invoke(false); return; }
        Plain?.Invoke(true);
        Live = "Press any button to see what it does.";
        Sync();
        _timer.Start();
    }

    private void Sync()
    {
        _game = Game?.Invoke() ?? ("", "");
        Title = _game.Key.Length > 0 ? _game.Name : "All games";
        var c = _settings.Current.ControllerFor(_game.Key);
        Problem = _game.Key.Length > 0 ? Unavailable?.Invoke(_game.Key, c) ?? "" : "";
        var modes = ButtonModes.Parse(c.ButtonModes);
        var map = Parse(c.ButtonMapping);
        var all = map.Keys.Concat(Names.Where(n => modes.Get(n) != ButtonMode.Normal)).Distinct(StringComparer.OrdinalIgnoreCase);
        Changes.Clear();
        foreach (var n in all) Changes.Add(new PadChange(n, map.GetValueOrDefault(n, ""), modes.Get(n)));
        OnPropertyChanged(nameof(HasChanges));
    }

    private static readonly string[] Names = [.. Enum.GetValues<GamepadButtons>().Where(b => b != GamepadButtons.None).Select(b => b.ToString()), "LeftTrigger", "RightTrigger"];

    /// <summary>"A=B,Paddle1=LeftThumb" as pairs. Public for tests.</summary>
    public static Dictionary<string, string> Parse(string text) => text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.Split('=', 2, StringSplitOptions.TrimEntries)).Where(p => p.Length == 2)
        .GroupBy(p => Full(p[0]), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Full(g.Last()[1]), StringComparer.OrdinalIgnoreCase);

    private static string Full(string n) => ControllerMapping.IsButton(n, out var b) ? b.ToString() : n;

    /// <summary>The same mapping with one button changed (to: null puts it back; a button made itself is no change). Public for tests.</summary>
    public static string With(string mapping, string from, string? to)
    {
        var map = Parse(mapping);
        if (to is null || to.Equals(from, StringComparison.OrdinalIgnoreCase)) map.Remove(from); else map[from] = to;
        return string.Join(",", map.Select(p => p.Key + "=" + p.Value));
    }

    /// <summary>"LB", "Cross", "Back button 1".</summary>
    public static string Say(string name) => name switch
    {
        "Paddle1" => "Back button 1", "Paddle2" => "Back button 2", "Paddle3" => "Back button 3", "Paddle4" => "Back button 4",
        "DPadUp" => "D-pad up", "DPadDown" => "D-pad down", "DPadLeft" => "D-pad left", "DPadRight" => "D-pad right", "None" => "Nothing",
        "LeftTrigger" => PadGlyphs.Current.Label("LT"), "RightTrigger" => PadGlyphs.Current.Label("RT"),
        _ => PadGlyphs.Current.Label(MappingViewModel.Short(name)),
    };

    // ---- Changing one ----

    [RelayCommand]
    private void Add()
    {
        if (Choosing) { Stop(); return; }
        Begin(Step.From, "Press the button to change");
    }

    [RelayCommand] private void Edit(PadChange? c) { if (c is null) return; _from = c.From; Begin(Step.To, $"{c.FromText}: press what it should do"); }
    /// <summary>A button that can't be pressed here (a handheld's back buttons).</summary>
    [RelayCommand] private void From(string? name) { if (name is { Length: > 0 }) { _from = name; Begin(Step.To, $"{Say(name)}: press what it should do"); } }
    [RelayCommand] private void Nothing() { if (_step == Step.To) Done("None"); }
    [RelayCommand] private void Cancel() => Stop();

    private void Begin(Step step, string prompt)
    {
        _step = step;
        _armed = false; // whatever's held now is the press that got here
        _until = Environment.TickCount64 + WaitMs;
        GamepadNavigator.Capturing = true;
        Prompt = prompt;
        Choosing = true;
        OnPropertyChanged(nameof(ChoosingFrom)); OnPropertyChanged(nameof(ChoosingTo));
    }

    private void Stop()
    {
        _step = Step.None;
        if (Choosing) GamepadNavigator.Capturing = false;
        Choosing = false;
        OnPropertyChanged(nameof(ChoosingFrom)); OnPropertyChanged(nameof(ChoosingTo));
    }

    private void Tick()
    {
        var pad = GamepadNavigator.Latest;
        byte paddles = GamepadNavigator.LatestPaddles;
        var buttons = pad?.Buttons ?? GamepadButtons.None;
        if (!Choosing) { ShowLive(buttons, paddles); return; }
        if (Environment.TickCount64 > _until) { Stop(); Live = "Nothing was pressed, so nothing changed."; return; }
        if (!_armed) { _armed = buttons == 0 && paddles == 0; return; }
        string? pressed = Pressed(buttons, paddles);
        if (pressed is null) return;
        if (_step == Step.From) { _from = pressed; Begin(Step.To, $"{Say(pressed)}: press what it should do"); }
        else if (!pressed.StartsWith("Paddle", StringComparison.Ordinal)) Done(pressed); // a game's controller has no back buttons
    }

    private static string? Pressed(GamepadButtons b, byte paddles)
    {
        for (int i = 0; i < 4; i++) if ((paddles & (1 << i)) != 0) return "Paddle" + (i + 1);
        foreach (var x in Enum.GetValues<GamepadButtons>()) if (x != GamepadButtons.None && x != GamepadButtons.Nexus && b.HasFlag(x)) return x.ToString();
        return null;
    }

    private void Done(string to)
    {
        string from = _from;
        Stop();
        Save(p => p with { ButtonMapping = With(p.ButtonMapping, from, to) });
        Live = to == "None" ? $"{Say(from)} does nothing now." : from == to ? $"{Say(from)} is itself again." : $"{Say(from)} is {Say(to)} now. Close this to try it.";
    }

    [RelayCommand] private void Remove(PadChange? c) { if (c is null) return; Save(p => p with { ButtonMapping = With(p.ButtonMapping, c.From, null), ButtonModes = ButtonModes.Parse(p.ButtonModes).With(c.From, ButtonMode.Normal).ToText() }); Live = $"{c.FromText} is itself again."; }

    /// <summary>Normal, turbo, toggle, round again.</summary>
    [RelayCommand]
    private void Mode(PadChange? c)
    {
        if (c is not { CanMode: true }) return;
        var next = c.Mode switch { ButtonMode.Normal => ButtonMode.Turbo, ButtonMode.Turbo => ButtonMode.Toggle, _ => ButtonMode.Normal };
        Save(p => p with { ButtonModes = ButtonModes.Parse(p.ButtonModes).With(c.From, next).ToText() });
        Live = next switch { ButtonMode.Turbo => $"{c.FromText} repeats while it's held.", ButtonMode.Toggle => $"{c.FromText} stays down until it's pressed again.", _ => $"{c.FromText} works as usual." };
    }

    [RelayCommand]
    private void Reset()
    {
        if (_game.Key.Length == 0) _settings.Update(s => s with { ButtonMapping = "", ButtonModes = "" });
        else Save(p => p with { ButtonMapping = "", ButtonModes = "" });
        Live = "Every button is itself again.";
        Sync();
    }

    private void Save(Func<ControllerProfile, ControllerProfile> change)
    {
        var (key, name) = _game;
        _settings.Update(s =>
        {
            var now = s.ControllerFor(key);
            if (key.Length == 0) { var d = change(now); return s with { ButtonMapping = d.ButtonMapping, ButtonModes = d.ButtonModes ?? "" }; }
            // Its own layout from here on, starting from the one in use; its other settings stay as they are.
            var own = s.GameProfile(key) ?? new ControllerProfile(key, name);
            if (!own.HasOwnLayout || s.GameProfile(key) is null)
                own = own with { ButtonMapping = now.ButtonMapping, GyroAim = now.GyroAim, GyroSensitivity = now.GyroSensitivity, GyroHoldButton = now.GyroHoldButton, ButtonModes = now.ButtonModes, TurboRate = now.TurboRate };
            return s.WithProfile(change(own) with { GameName = name, OwnLayout = null });
        });
        Sync();
    }

    private void ShowLive(GamepadButtons b, byte paddles)
    {
        if (b == _shown && paddles == _shownPaddles) return;
        (_shown, _shownPaddles) = (b, paddles);
        if (Pressed(b, paddles) is not { } p) return;
        var c = Changes.FirstOrDefault(x => x.From.Equals(p, StringComparison.OrdinalIgnoreCase));
        Live = c is null ? $"{Say(p)}: itself" : $"{c.FromText} → {c.ToText}" + (c.Mode == ButtonMode.Normal ? "" : $" ({c.ModeText.ToLowerInvariant()})");
    }
}
