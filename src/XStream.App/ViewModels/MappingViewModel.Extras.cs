using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>A macro in the Mapping page's list.</summary>
public sealed partial class MacroItemViewModel(int index, Macro macro, IRelayCommand<MacroItemViewModel> edit, IRelayCommand<MacroItemViewModel> delete) : ObservableObject
{
    public int Index { get; } = index;
    public Macro Macro { get; } = macro;
    public string Trigger => Macro.Trigger.Describe();
    public string Steps => Macro.Describe();
    public string Length => $"{Macro.TotalMs / 1000.0:0.0#} s";
    public IRelayCommand<MacroItemViewModel> EditCommand { get; } = edit;
    public IRelayCommand<MacroItemViewModel> DeleteCommand { get; } = delete;
}

/// <summary>
/// The Mapping page's sticks, triggers, macros and touch controls. Each follows the per-game system: for a game,
/// "Same as all games" stores nothing (it follows the defaults), "Its own" stores the game's own. Saved at once; a
/// running stream switches straight away.
/// </summary>
public sealed partial class MappingViewModel
{
    private bool _loadingExtras;

    // ---- Sticks and triggers ------------------------------------------------------------------------------
    public string[] ScopeNames { get; } = ["Same as all games", "Its own"];
    public string[] StickNames { get; } = ["Left stick", "Right stick"];
    public string[] CurveNames { get; } = ["Linear", "Smooth (exponential)", "Aggressive", "Custom"];

    /// <summary>The game's sticks: 0 same as all games, 1 its own (always "own" for All games).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SticksEditable))] public partial int SticksScopeIndex { get; set; }
    public bool SticksEditable => !EditingGame || SticksScopeIndex == 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Shape), nameof(InnerText), nameof(OuterText), nameof(AntiText), nameof(ExponentText), nameof(CurveCustom), nameof(SticksSummary))]
    public partial StickTuning Tuning { get; set; } = StickTuning.Default;
    /// <summary>Which stick the sliders change.</summary>
    [ObservableProperty] public partial int StickIndex { get; set; }
    [ObservableProperty] public partial double Inner { get; set; }
    [ObservableProperty] public partial double Outer { get; set; } = 1;
    [ObservableProperty] public partial int CurveIndex { get; set; }
    [ObservableProperty] public partial double Exponent { get; set; } = 1;
    [ObservableProperty] public partial double Anti { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TriggerText))] public partial double TriggerDeadzone { get; set; }
    [ObservableProperty] public partial bool HairLeft { get; set; }
    [ObservableProperty] public partial bool HairRight { get; set; }

    /// <summary>The chosen stick's shape (what the preview draws).</summary>
    public StickShape Shape => StickIndex == 0 ? Tuning.Left : Tuning.Right;
    public bool CurveCustom => Shape.Curve == StickCurve.Custom;
    public string InnerText => $"{Shape.Inner * 100:0}%";
    public string OuterText => $"{Shape.Outer * 100:0}%";
    public string AntiText => Shape.AntiDeadzone > 0 ? $"{Shape.AntiDeadzone * 100:0}%" : "Off";
    public string ExponentText => $"{Shape.Exponent:0.0}";
    public string TriggerText => TriggerDeadzone > 0 ? $"{TriggerDeadzone * 100:0}%" : "Off";
    public string SticksSummary => Tuning.IsDefault ? "Standard: a small deadzone, straight response." : Tuning.Describe() is { Length: > 0 } d ? char.ToUpperInvariant(d[0]) + d[1..] + "." : "";
    public string SticksDefaultsText => "All games: " + (StickTuning.Parse(_store.Current.StickTuning) is { IsDefault: false } t ? t.Describe() : "standard") + ".";

    partial void OnSticksScopeIndexChanged(int value)
    {
        if (_loadingExtras) return;
        if (value == 0) SaveSticks(null);
        else SaveSticks(Tuning.ToText());
    }
    partial void OnStickIndexChanged(int value) => LoadShapeSliders();
    partial void OnInnerChanged(double value) => EditShape(s => s with { Inner = (float)value });
    partial void OnOuterChanged(double value) => EditShape(s => s with { Outer = (float)value });
    partial void OnCurveIndexChanged(int value) => EditShape(s => s with { Curve = (StickCurve)Math.Clamp(value, 0, 3) });
    partial void OnExponentChanged(double value) => EditShape(s => s with { Exponent = (float)value });
    partial void OnAntiChanged(double value) => EditShape(s => s with { AntiDeadzone = (float)value });
    partial void OnTriggerDeadzoneChanged(double value) => EditTriggers();
    partial void OnHairLeftChanged(bool value) => EditTriggers();
    partial void OnHairRightChanged(bool value) => EditTriggers();

    private void EditShape(Func<StickShape, StickShape> change)
    {
        if (_loadingExtras) return;
        var s = change(Shape).Clamped();
        Tuning = StickIndex == 0 ? Tuning with { Left = s } : Tuning with { Right = s };
        SaveSticks(Tuning.ToText());
    }

    private void EditTriggers()
    {
        if (_loadingExtras) return;
        float dz = (float)Math.Round(TriggerDeadzone, 2);
        Tuning = Tuning with { LeftTrigger = new TriggerShape(dz, HairLeft), RightTrigger = new TriggerShape(dz, HairRight) };
        SaveSticks(Tuning.ToText());
    }

    private void LoadShapeSliders()
    {
        bool was = _loadingExtras;
        _loadingExtras = true;
        try
        {
            var s = Shape;
            Inner = s.Inner; Outer = s.Outer; CurveIndex = (int)s.Curve; Exponent = s.Exponent; Anti = s.AntiDeadzone;
            OnPropertyChanged(nameof(Shape)); OnPropertyChanged(nameof(InnerText)); OnPropertyChanged(nameof(OuterText));
            OnPropertyChanged(nameof(AntiText)); OnPropertyChanged(nameof(ExponentText)); OnPropertyChanged(nameof(CurveCustom));
        }
        finally { _loadingExtras = was; }
    }

    /// <summary>Sticks and triggers back to the standard feel (for this layout).</summary>
    [RelayCommand]
    private void ResetSticks()
    {
        Tuning = StickTuning.Default;
        LoadExtrasSliders();
        SaveSticks(EditingGame && SticksScopeIndex == 0 ? null : "");
    }

    private void SaveSticks(string? text)
    {
        if (_loading || Selected is not { } g) return;
        if (g.IsDefault) Save(s => s with { StickTuning = text ?? "" });
        else SaveGameExtra(g, p => p with { StickTuning = text });
        if (text is null) { Tuning = StickTuning.Parse(_store.Current.StickTuning); LoadExtrasSliders(); }
        OnPropertyChanged(nameof(SticksSummary));
    }

    // ---- Live preview -------------------------------------------------------------------------------------
    /// <summary>A controller is connected to the launcher (the preview shows its sticks).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewHint))] public partial bool HasPad { get; set; }
    [ObservableProperty] public partial double RawX { get; set; }
    [ObservableProperty] public partial double RawY { get; set; }
    public string PreviewHint => HasPad ? "Move the stick: grey is the controller, green is what the console gets." : "Connect a controller to see your stick here.";

    private GamepadState? _demoPad;

    /// <summary>Screenshots: a pretend left stick at "x,y" (no controller needed), and the macro editor open if asked.</summary>
    public void DemoStick(string xy, bool macroEditor)
    {
        var p = xy.Split(',');
        float x = p.Length > 0 && float.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, out float a) ? a : 0.5f;
        float y = p.Length > 1 && float.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out float b) ? b : 0.3f;
        _demoPad = new GamepadState(0, 0, x, y, 0, 0, 0, 0);
        if (macroEditor) { NewMacroCommand.Execute(null); StepsText = "LB + A for 200 ms, wait 50 ms, B, wait 50 ms, B"; }
    }

    /// <summary>The launcher's controller now (null: none). Called about 30 times a second while the page is showing.</summary>
    public void Preview(GamepadState? pad, double nowMs)
    {
        pad ??= _demoPad;
        HasPad = pad is not null;
        var p = pad ?? default;
        RawX = StickIndex == 0 ? p.LeftX : p.RightX;
        RawY = StickIndex == 0 ? p.LeftY : p.RightY;
        if (_recorder is not null) RecordTick(p, nowMs);
    }

    // ---- Macros -------------------------------------------------------------------------------------------
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MacrosEditable))] public partial int MacrosScopeIndex { get; set; }
    public bool MacrosEditable => !EditingGame || MacrosScopeIndex == 1;
    public ObservableCollection<MacroItemViewModel> Macros { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoMacros))] public partial int MacroCount { get; set; }
    public bool NoMacros => MacroCount == 0;
    private MacroSet _macros = MacroSet.None;

    /// <summary>What can start a macro (stored name, shown name).</summary>
    public static readonly (string Name, string Label)[] MacroTriggers =
    [
        ("Paddle1", "P1 (back paddle)"), ("Paddle2", "P2 (back paddle)"), ("Paddle3", "P3 (back paddle)"), ("Paddle4", "P4 (back paddle)"),
        ("LeftThumb", "LS (left stick click)"), ("RightThumb", "RS (right stick click)"), ("View", "View"),
        ("DPadUp", "D-pad up"), ("DPadDown", "D-pad down"), ("DPadLeft", "D-pad left"), ("DPadRight", "D-pad right"),
        ("LeftShoulder+RightShoulder", "LB + RB"), ("View+A", "View + A"), ("View+B", "View + B"), ("LeftThumb+RightThumb", "LS + RS"),
        ("Key", "A key on the keyboard"),
    ];
    public string[] MacroTriggerNames { get; } = MacroTriggers.Select(t => t.Label).ToArray();

    /// <summary>The macro being made or changed (-1: a new one; null: none).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Editing), nameof(EditTitle))] public partial int? EditIndex { get; set; }
    public bool Editing => EditIndex is not null;
    public string EditTitle => EditIndex is -1 ? "New macro" : "Change macro";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TriggerIsKey))] public partial int TriggerIndex { get; set; }
    public bool TriggerIsKey => MacroTriggers[Math.Clamp(TriggerIndex, 0, MacroTriggers.Length - 1)].Name == "Key";
    [ObservableProperty] public partial string TriggerKey { get; set; } = "";
    [ObservableProperty] public partial string StepsText { get; set; } = "";
    [ObservableProperty] public partial string StepsInfo { get; set; } = "";
    [ObservableProperty] public partial bool StepsOk { get; set; }
    public string[] WaitSteps { get; } = ["50", "100", "250", "500"];
    public string[] StepButtons { get; } = ["A", "B", "X", "Y", "LB", "RB", "LT", "RT", "Up", "Down", "Left", "Right", "LS", "RS", "View", "Menu"];

    partial void OnMacrosScopeIndexChanged(int value)
    {
        if (_loadingExtras || Selected is not { IsDefault: false } g) return;
        SaveGameExtra(g, p => p with { Macros = value == 0 ? null : _macros.ToText() });
        if (value == 0) LoadMacros(MacroSet.Parse(_store.Current.Macros));
        EditIndex = null;
    }
    partial void OnStepsTextChanged(string value) => CheckSteps();
    partial void OnTriggerIndexChanged(int value) => CheckSteps();
    partial void OnTriggerKeyChanged(string value) => CheckSteps();

    private void LoadMacros(MacroSet set)
    {
        _macros = set;
        Macros.Clear();
        for (int i = 0; i < set.Items.Count; i++) Macros.Add(new MacroItemViewModel(i, set.Items[i], EditMacroCommand, DeleteMacroCommand));
        MacroCount = Macros.Count;
    }

    [RelayCommand]
    private void NewMacro()
    {
        StopRecording();
        // The first trigger no other macro uses.
        int free = Array.FindIndex(MacroTriggers, t => t.Name != "Key" && !_macros.Items.Any(m => m.Trigger.ToText() == Trigger(t.Name)));
        TriggerIndex = Math.Max(0, free);
        TriggerKey = "";
        StepsText = "A, wait 50 ms, B";
        EditIndex = -1;
    }

    [RelayCommand]
    private void EditMacro(MacroItemViewModel? item)
    {
        if (item is null) return;
        StopRecording();
        var t = item.Macro.Trigger;
        if (t.Key >= 0) { TriggerIndex = Array.FindIndex(MacroTriggers, x => x.Name == "Key"); TriggerKey = KeyNames.Name(t.Key); }
        else
        {
            int i = Array.FindIndex(MacroTriggers, x => Trigger(x.Name) == t.ToText());
            TriggerIndex = Math.Max(0, i);
            TriggerKey = "";
        }
        StepsText = string.Join(", ", item.Macro.Steps.Select(s => s.Describe()));
        EditIndex = item.Index;
    }

    [RelayCommand]
    private void DeleteMacro(MacroItemViewModel? item)
    {
        if (item is null) return;
        SaveMacros(_macros.Without(item.Index));
        if (EditIndex == item.Index) EditIndex = null;
    }

    [RelayCommand]
    private void CancelMacro() { StopRecording(); EditIndex = null; }

    [RelayCommand]
    private void SaveMacro()
    {
        StopRecording();
        if (EditIndex is not { } index || BuildMacro() is not { } m) return;
        // One macro per trigger: another with the same trigger is replaced.
        var set = _macros;
        int same = set.Items.ToList().FindIndex(x => x.Trigger == m.Trigger);
        if (same >= 0 && same != index) { set = set.Without(same); if (index > same) index--; }
        SaveMacros(set.With(m, index));
        EditIndex = null;
    }

    [RelayCommand]
    private void AddStep(string? button)
    {
        if (string.IsNullOrEmpty(button)) return;
        StepsText = Append(StepsText, button);
    }

    [RelayCommand]
    private void AddWait(string? ms) => StepsText = Append(StepsText, $"wait {(int.TryParse(ms, out int v) ? Math.Clamp(v, 10, 5000) : 100)} ms");

    [RelayCommand]
    private void ClearSteps() { StopRecording(); StepsText = ""; }

    private static string Append(string text, string step) => text.Trim().Length == 0 ? step : text.TrimEnd().TrimEnd(',') + ", " + step;

    private static string Trigger(string name) => MacroTrigger.TryParse(name, out var t) ? t.ToText() : name;

    private MacroTrigger? CurrentTrigger()
    {
        var (name, _) = MacroTriggers[Math.Clamp(TriggerIndex, 0, MacroTriggers.Length - 1)];
        if (name == "Key")
            return KeyNames.TryParse(TriggerKey, out int code) && !KeyNames.IsReserved(code) && code < KeyNames.MouseBase ? new MacroTrigger(0, 0, code) : null;
        return MacroTrigger.TryParse(name, out var t) ? t : null;
    }

    private Macro? BuildMacro()
    {
        if (CurrentTrigger() is not { } t || MacroSet.TrySteps(StepsText, out _) is not { Count: > 0 } steps) return null;
        var m = Macro.Make(t, steps);
        return m.Steps.Length > 0 ? m : null;
    }

    private void CheckSteps()
    {
        if (TriggerIsKey && CurrentTrigger() is null)
        {
            StepsOk = false;
            StepsInfo = TriggerKey.Trim().Length == 0 ? "Type the key's name (G, F5, Space…)." : $"\"{TriggerKey}\" isn't a key Vexel knows (or it's one Vexel keeps).";
            return;
        }
        var steps = MacroSet.TrySteps(StepsText, out string bad);
        if (steps is null) { StepsOk = false; StepsInfo = $"Couldn't read \"{bad}\". Use button names, + for together, and \"wait 50 ms\"."; return; }
        if (steps.Count == 0) { StepsOk = false; StepsInfo = "Add a button or two."; return; }
        var m = Macro.Make(default, steps);
        int total = steps.Sum(s => Math.Max(MacroStep.MinMs, s.Ms));
        StepsOk = m.Steps.Length > 0;
        StepsInfo = $"{m.Steps.Count(s => !s.IsWait)} presses, {m.TotalMs / 1000.0:0.0#} s"
                    + (total > Macro.MaxTotalMs ? ". Cut to 10 s, the longest a macro can be." : ".")
                    + (TriggerIsKey ? " Tip: pick a key keyboard and mouse play doesn't use." : "");
    }

    private void SaveMacros(MacroSet set)
    {
        if (_loading || Selected is not { } g) return;
        string text = set.ToText();
        if (g.IsDefault) Save(s => s with { Macros = text });
        else
        {
            SaveGameExtra(g, p => p with { Macros = text });
            _loadingExtras = true;
            try { MacrosScopeIndex = 1; } finally { _loadingExtras = false; }
            OnPropertyChanged(nameof(MacrosEditable));
        }
        LoadMacros(set);
    }

    // ---- Recording a macro from the controller ------------------------------------------------------------
    private MacroRecorder? _recorder;
    private bool _holds;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RecordLabel))] public partial bool Recording { get; set; }
    public string RecordLabel => Recording ? "Stop recording" : "Record from controller";

    [RelayCommand]
    private void Record()
    {
        if (Recording) { StopRecording(); return; }
        var pad = Services.GamepadNavigator.Latest;
        if (pad is null) { StepsInfo = "Connect a controller to record from it."; return; }
        _recorder = new MacroRecorder(MacroRecorder.Bits(pad.Value), Environment.TickCount64);
        if (!_holds) { _holds = true; var other = Services.GamepadNavigator.Hold; Services.GamepadNavigator.Hold = () => Recording || other?.Invoke() == true; }
        Recording = true;
        StepsInfo = "Recording: press the buttons. It stops 2 seconds after you let go, or at 10 seconds.";
    }

    private void RecordTick(in GamepadState pad, double nowMs)
    {
        if (_recorder is not { } r) return;
        long now = Environment.TickCount64;
        r.Sample(MacroRecorder.Bits(pad), now);
        if (r.IsFull(now) || r.QuietMs(now) >= 2000) StopRecording();
    }

    private void StopRecording()
    {
        if (_recorder is not { } r) return;
        _recorder = null;
        Recording = false;
        var steps = r.Finish(Environment.TickCount64);
        if (steps.Count > 0) StepsText = string.Join(", ", steps.Select(s => s.Describe()));
        else CheckSteps();
    }

    // ---- Touch controls -----------------------------------------------------------------------------------
    public string[] TouchNames { get; } = ["Off", "Auto", "Always"];
    public string[] GameTouchNames { get; } = ["Same as all games", "Off", "Auto", "Always"];
    [ObservableProperty] public partial int TouchIndex { get; set; }
    [ObservableProperty] public partial int GameTouchIndex { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TouchSizeText))] public partial double TouchSize { get; set; } = 1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TouchOpacityText))] public partial double TouchOpacity { get; set; } = 0.5;
    public string TouchSizeText => $"{TouchSize * 100:0}%";
    public string TouchOpacityText => $"{TouchOpacity * 100:0}%";

    partial void OnTouchIndexChanged(int value)
    {
        if (_loadingExtras) return;
        var mode = (TouchControlsMode)Math.Clamp(value, 0, 2);
        Save(s => s with { TouchControls = mode });
    }
    partial void OnGameTouchIndexChanged(int value)
    {
        if (_loadingExtras || Selected is not { IsDefault: false } g) return;
        TouchControlsMode? mode = value == 0 ? null : (TouchControlsMode)Math.Clamp(value - 1, 0, 2);
        SaveGameExtra(g, p => p with { TouchControls = mode });
    }
    partial void OnTouchSizeChanged(double value)
    {
        if (_loadingExtras) return;
        double v = Math.Round(value, 2);
        Save(s => s with { TouchSize = v });
    }
    partial void OnTouchOpacityChanged(double value)
    {
        if (_loadingExtras) return;
        double v = Math.Round(value, 2);
        Save(s => s with { TouchOpacity = v });
    }

    // ---- Load / save --------------------------------------------------------------------------------------
    /// <summary>Fill the sticks, macros and touch sections for the chosen game (or All games).</summary>
    private void LoadExtras()
    {
        _loadingExtras = true;
        try
        {
            var s = _store.Current;
            var p = s.GameProfile(Selected is { IsDefault: false } g ? g.Key : null);
            SticksScopeIndex = p?.StickTuning is null ? 0 : 1;
            Tuning = StickTuning.Parse(p?.StickTuning ?? s.StickTuning);
            LoadExtrasSliders();
            MacrosScopeIndex = p?.Macros is null ? 0 : 1;
            LoadMacros(MacroSet.Parse(p?.Macros ?? s.Macros));
            TouchIndex = (int)s.TouchControls;
            GameTouchIndex = p?.TouchControls is { } t ? (int)t + 1 : 0;
            TouchSize = Math.Clamp(s.TouchSize, TouchControls.MinSize, TouchControls.MaxSize);
            TouchOpacity = Math.Clamp(s.TouchOpacity, TouchControls.MinOpacity, TouchControls.MaxOpacity);
            if (EditIndex is not null && _recorder is null) EditIndex = null;
        }
        finally { _loadingExtras = false; }
        OnPropertyChanged(nameof(SticksEditable)); OnPropertyChanged(nameof(MacrosEditable)); OnPropertyChanged(nameof(SticksDefaultsText));
    }

    private void LoadExtrasSliders()
    {
        bool was = _loadingExtras;
        _loadingExtras = true;
        try
        {
            LoadShapeSliders();
            TriggerDeadzone = Tuning.LeftTrigger.Deadzone;
            HairLeft = Tuning.LeftTrigger.Hair;
            HairRight = Tuning.RightTrigger.Hair;
            OnPropertyChanged(nameof(SticksSummary));
        }
        finally { _loadingExtras = was; }
    }

    /// <summary>Change a game's profile (made settings-only if it has none, dropped if nothing's left in it).</summary>
    private void SaveGameExtra(MappingGameViewModel g, Func<ControllerProfile, ControllerProfile> change)
    {
        Save(s =>
        {
            var p = change(s.GameProfile(g.Key) ?? new ControllerProfile(g.Key, g.Name) { OwnLayout = false });
            return p is { HasOwnLayout: false, HasOverrides: false } ? s.WithoutProfile(g.Key) : s.WithProfile(p);
        });
        g.HasSettings = GameHasOverrides = _store.Current.GameProfile(g.Key) is { HasOverrides: true };
    }
}
