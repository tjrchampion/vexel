using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using XStream.Core.Audio;
using XStream.Core.Input;
using XStream.Core.Xbox;

namespace XStream.App.Services;

/// <summary>
/// Drives the launcher with a controller (the ROG Ally X's built-in pad, or any Xbox/DualSense pad), the
/// way a console UI works:
///   D-pad / left stick  move to the nearest control in that direction (spatial, not tab order)
///   A                   press / toggle / pick; cycles a dropdown
///   Left / Right        change a slider or dropdown that has focus
///   B                   back          LB / RB   previous / next page
///   Y                   refresh       Menu      stream the selected (last used) console
///   X                   options for what's focused (couch mode)
/// Polls at 60 Hz on the UI thread; paused while a stream runs (the stream reads the pad itself).
/// </summary>
public sealed class GamepadNavigator : IDisposable
{
    private TopLevel _top;
    private readonly TopLevel _main;
    /// <summary>The window being driven: Vexel's, or the quick menu's overlay over a game while it's open.</summary>
    public TopLevel Target
    {
        get => _top;
        set { _top = value ?? _main; FocusDefaultSoon(); }
    }
    private readonly DispatcherTimer _timer;
    /// <summary>While a stream has the controller: only the handheld's own buttons (they aren't part of it).</summary>
    private readonly DispatcherTimer _buttonsOnly;
    /// <summary>Just turned on: buttons already held (the ones that opened a menu) aren't presses.</summary>
    private bool _settle;
    private IGamepadBackend? _backend;
    private GamepadState[] _states = [];
    private bool[] _connected = [];
    private GamepadButtons _held;
    private GamepadButtons _repeatButton;
    private DateTime _repeatAt;

    /// <summary>Sees the controllers each poll first; true: they only woke the screensaver.</summary>
    public WatchPads? Watch { get; set; }
    public delegate bool WatchPads(ReadOnlySpan<GamepadState> states, ReadOnlySpan<bool> connected);

    public event Action? Back;
    public event Action<int>? SwitchPage;   // -1 = previous, +1 = next
    public event Action? Start;
    public event Action? Refresh;
    /// <summary>LT / RT (-1 / +1): rows on Home, categories in the Store.</summary>
    public event Action<int>? Step;
    private bool _ltHeld, _rtHeld;
    /// <summary>X: options for the focused control (its DataContext).</summary>
    public event Action<object?>? Options;
    /// <summary>The quick menu: a tap of the Xbox button, both sticks pressed in, or a short press of a handheld's own
    /// menu button (ROG Ally). Works while a game is in front too, so Vexel can come forward over it.</summary>
    public event Action? QuickMenu;
    /// <summary>The Xbox button or the handheld's button was held: that's the system's (the app switcher), not Vexel's.</summary>
    public event Action? LongPress;
    /// <summary>How long the Xbox button has to be held to count as held (Windows' own app switcher takes it then).</summary>
    public const int HoldMs = 500;
    private long _nexusDownAt = -1;
    /// <summary>The window in front is another app's and the buttons were left to the system there (both sticks still work).</summary>
    public Func<bool>? SystemHasButtons { get; set; }
    /// <summary>True while Vexel is behind a game: then only the quick menu's buttons do anything here.</summary>
    public Func<bool>? Background { get; set; }
    private XStream.Core.Handheld.HandheldButtons? _handheldButtons;
    /// <summary>Set by the app: is answering the handheld's own buttons turned on (off by default)?</summary>
    public Func<bool>? HandheldButtonsOn { get; set; }
    /// <summary>The handheld's own button was pressed (after <see cref="QuickMenu"/>), so the maker's app can be sent away.</summary>
    public event Action? HandheldButton;

    public bool Available { get; private set; }
    /// <summary>Controllers connected right now (-1: not known, i.e. not polling).</summary>
    public int Connected { get; private set; } = -1;
    /// <summary>Raised on the UI thread when <see cref="Connected"/> changes.</summary>
    public event Action? ConnectedChanged;
    /// <summary>The first connected controller's kind (PlayStation ones get their own button names).</summary>
    public XStream.Core.Input.PadKind Kind { get; private set; }
    public string? BackendName => _backend?.Name;

    /// <summary>The first connected controller as of the last poll (null: none, or not polling). The Mapping page's live stick preview and macro recording read it.</summary>
    public static GamepadState? Latest { get; private set; }
    /// <summary>While this says so, the controller doesn't move around the launcher (a macro is being recorded from it).</summary>
    public static Func<bool>? Hold { get; set; }
    /// <summary>The first controller's back paddles, with the handheld's own back buttons.</summary>
    public static byte LatestPaddles { get; private set; }
    /// <summary>A microphone button is being chosen: every paddle is wanted.</summary>
    public static bool Capturing { get; set; }
    /// <summary>Read but not driven (controller navigation is off and a voice party's microphone button is wanted).</summary>
    public bool ListenOnly { get; set; }
    /// <summary>The microphone button, while it's Vexel's to watch (in a party, no stream: a stream watches it itself).</summary>
    public Func<MicTrigger>? Mic { get; set; }
    public event Action<bool>? MicChanged;
    private bool _micHeld;
    private XStream.Core.Handheld.BackButtons? _back;
    /// <summary>ROG Ally: M1 and M2 are set to keys.</summary>
    public Func<bool>? AllyButtons { get; set; }
    private bool _extras;
    private DateTime _noExtrasUntil;

    /// <summary>Windows reads Xbox pads through XInput, which can't see an Elite's paddles: SDL is used while they're wanted.</summary>
    private bool WantExtras(MicTrigger mic) => OperatingSystem.IsWindows() && XStream.Core.Handheld.HandheldDevice.Current is null && (Capturing || mic.Paddles != 0);

    /// <summary>The microphone button, then the buttons left for everything else.</summary>
    private void PollMic(MicTrigger mic)
    {
        LatestPaddles = 0;
        if (Capturing || mic.Paddles != 0)
        {
            if (XStream.Core.Handheld.HandheldDevice.Current is not null) LatestPaddles = (_back ??= new(() => AllyButtons?.Invoke() == true)).Read();
            for (int i = 0; i < _states.Length; i++) if (_connected[i]) LatestPaddles |= _backend!.Extras(i).Paddles;
        }
        bool held = false;
        if (!mic.IsEmpty && !Capturing)
        {
            bool any = false;
            for (int i = 0; i < _states.Length; i++) if (_connected[i]) { any = true; held |= mic.Held(_states[i], LatestPaddles); }
            if (!any) held = mic.Held(default, LatestPaddles); // a key or a back button needs no controller
        }
        if (held != _micHeld) { _micHeld = held; MicChanged?.Invoke(held); }
    }

    public GamepadNavigator(TopLevel top)
    {
        _top = _main = top;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, (_, _) => Tick());
        _buttonsOnly = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) =>
        {
            PollStreamHold();
            if (PollHandheldButtons() && SystemHasButtons?.Invoke() != true) { QuickMenu?.Invoke(); HandheldButton?.Invoke(); }
        });
        _buttonsOnly.Stop();
        _timer.Stop(); // this constructor starts it; only poll once Enable() is called
    }

    public void Enable()
    {
        if (_backend is null)
        {
            try
            {
                _extras = WantExtras(Mic?.Invoke() ?? MicTrigger.None);
                _backend = GamepadBackends.CreateDefault(_extras);
                _states = new GamepadState[_backend.MaxPads];
                _connected = new bool[_backend.MaxPads];
                Available = true;
            }
            catch { Available = false; return; } // no SDL2 / XInput: keyboard and mouse still work
        }
        _held = GamepadButtons.None;
        _nexusDownAt = -1;
        _buttonsOnly.Stop();
        if (!_timer.IsEnabled) _settle = true;
        _timer.Start();
    }

    /// <summary>Windows, while a stream has the controller: a held Xbox button still brings up the app switcher (a tap is the console's).</summary>
    public Func<bool>? StreamHasPad { get; set; }
    private XInputBackend? _holdPads;
    private readonly GamepadState[] _holdStates = new GamepadState[4];
    private readonly bool[] _holdConnected = new bool[4];
    private void PollStreamHold()
    {
        if (!OperatingSystem.IsWindows() || StreamHasPad?.Invoke() != true) { _nexusDownAt = -1; return; }
        try
        {
            (_holdPads ??= new XInputBackend()).Poll(_holdStates, _holdConnected);
            bool down = false;
            for (int i = 0; i < 4; i++) down |= _holdConnected[i] && _holdStates[i].Buttons.HasFlag(GamepadButtons.Nexus);
            if (!down) _nexusDownAt = -1;
            else if (_nexusDownAt == -1) _nexusDownAt = Environment.TickCount64;
            else if (_nexusDownAt >= 0 && Environment.TickCount64 - _nexusDownAt >= HoldMs) { _nexusDownAt = -2; LongPress?.Invoke(); } // once
        }
        catch { /* no XInput: the system's own hold is all there is */ }
    }

    /// <summary>Setting up the handheld's button: a press goes to the setup (it's the test), not to opening the menu.</summary>
    public Func<XStream.Core.Handheld.ButtonPress, bool>? ButtonTest { get; set; }
    private int _buttonsOpened = -1;

    /// <summary>The handheld's own buttons, read only while that's turned on (the device is let go when it's off).</summary>
    private bool PollHandheldButtons()
    {
        if (HandheldButtonsOn?.Invoke() != true)
        {
            if (_handheldButtons is not null) { _handheldButtons.Dispose(); _handheldButtons = null; }
            return false;
        }
        // "Try again" in the setup: let go of the device and open it afresh.
        if (_handheldButtons is not null && _buttonsOpened != XStream.Core.Handheld.HandheldButtons.Generation) { _handheldButtons.Dispose(); _handheldButtons = null; }
        if (_handheldButtons is null && XStream.Core.Handheld.HandheldButtons.Supported(XStream.Core.Handheld.HandheldDevice.Current))
        {
            _handheldButtons = new XStream.Core.Handheld.HandheldButtons(StreamLauncher.Trace);
            _buttonsOpened = XStream.Core.Handheld.HandheldButtons.Generation;
        }
        var press = _handheldButtons?.Poll() ?? XStream.Core.Handheld.ButtonPress.None;
        if (press != XStream.Core.Handheld.ButtonPress.None && ButtonTest?.Invoke(press) == true) return false;
        if (press == XStream.Core.Handheld.ButtonPress.Long) { StreamLauncher.Trace("Handheld button held: left to the system"); LongPress?.Invoke(); }
        return press == XStream.Core.Handheld.ButtonPress.Short;
    }

    /// <summary>Stop polling and release the controller (so the stream process has it to itself).</summary>
    public void Disable()
    {
        if (Connected != -1) { Connected = -1; ConnectedChanged?.Invoke(); }
        Latest = null;
        LatestPaddles = 0;
        if (_micHeld) { _micHeld = false; MicChanged?.Invoke(false); }
        _timer.Stop();
        _backend?.Dispose();
        _backend = null;
        _buttonsOnly.Start();
    }

    private void Tick()
    {
        if (_backend is null) return;
        var mic = Mic?.Invoke() ?? MicTrigger.None;
        if (WantExtras(mic) != _extras && DateTime.UtcNow > _noExtrasUntil)
        {
            _noExtrasUntil = DateTime.UtcNow.AddSeconds(1);
            _backend.Dispose();
            _backend = null;
            Enable();
            _settle = true;
            if (_backend is null) return;
        }
        try { _backend.Poll(_states, _connected); }
        catch { Disable(); Available = false; return; }

        int count = 0;
        foreach (var c in _connected) if (c) count++;
        int first = Array.IndexOf(_connected, true);
        var kind = first >= 0 ? _backend.Extras(first).Kind : XStream.Core.Input.PadKind.Xbox;
        if (count != Connected || kind != Kind) { Connected = count; Kind = kind; ConnectedChanged?.Invoke(); }
        Latest = first >= 0 ? _states[first] : null;
        PollMic(mic);
        if (Watch?.Invoke(_states, _connected) == true) { _settle = true; _repeatButton = 0; _nexusDownAt = -1; return; }
        if (ListenOnly && !Capturing) { _held = GamepadButtons.None; _nexusDownAt = -1; return; }
        if (Hold?.Invoke() == true)
        {
            // Buttons held when recording ends aren't new presses.
            _held = GamepadButtons.None;
            for (int i = 0; i < _states.Length; i++) if (_connected[i]) _held |= _states[i].Buttons;
            return;
        }

        var now = GamepadButtons.None;
        for (int i = 0; i < _states.Length; i++)
        {
            if (!_connected[i]) continue;
            var s = _states[i];
            now |= s.Buttons;
            // Left stick acts as a D-pad (Y up = positive).
            if (s.LeftY > 0.6f) now |= GamepadButtons.DPadUp;
            if (s.LeftY < -0.6f) now |= GamepadButtons.DPadDown;
            if (s.LeftX < -0.6f) now |= GamepadButtons.DPadLeft;
            if (s.LeftX > 0.6f) now |= GamepadButtons.DPadRight;
        }
        if (_micHeld) now &= ~mic.Buttons; // talking isn't moving around
        if (_settle) { _held = now; if (now != 0) return; _settle = false; }
        var pressed = now & ~_held;
        var before = _held;
        _held = now;

        // The quick menu: a tap of the Xbox button (opened as it's let go: held, it's Windows' app switcher), or both
        // sticks pressed in (for pads and handhelds without one), or the handheld's own.
        const GamepadButtons sticks = GamepadButtons.LeftThumb | GamepadButtons.RightThumb;
        bool tap = false;
        if (pressed.HasFlag(GamepadButtons.Nexus)) _nexusDownAt = Environment.TickCount64;
        else if (_nexusDownAt >= 0)
        {
            // Held: said while it's still down, once. Let go before that: a tap.
            bool held = Environment.TickCount64 - _nexusDownAt >= HoldMs;
            if (held) { _nexusDownAt = -1; LongPress?.Invoke(); }
            else if (!now.HasFlag(GamepadButtons.Nexus)) { _nexusDownAt = -1; tap = true; }
        }
        bool quick = tap || ((now & sticks) == sticks && (before & sticks) != sticks);
        bool oem = PollHandheldButtons();
        if ((tap || oem) && SystemHasButtons?.Invoke() == true) { tap = oem = false; quick = (now & sticks) == sticks && (before & sticks) != sticks; }
        if (quick || oem) { QuickMenu?.Invoke(); if (oem) HandheldButton?.Invoke(); return; }
        if (Background?.Invoke() == true) { _repeatButton = 0; return; }

        const GamepadButtons dirs = GamepadButtons.DPadUp | GamepadButtons.DPadDown | GamepadButtons.DPadLeft | GamepadButtons.DPadRight;
        bool lt = false, rt = false;
        for (int i = 0; i < _states.Length; i++) if (_connected[i]) { lt |= _states[i].LeftTrigger > 0.5f; rt |= _states[i].RightTrigger > 0.5f; }
        bool ltNow = lt && !_ltHeld, rtNow = rt && !_rtHeld;
        (_ltHeld, _rtHeld) = (lt, rt);
        if (ltNow || rtNow) { UiSounds.Play(UiSound.Move); Step?.Invoke(ltNow ? -1 : +1); }

        bool repeat = false;
        // Held direction repeats: first after 400 ms, then every 110 ms.
        if ((pressed & dirs) != 0)
        {
            _repeatButton = Lowest(pressed & dirs);
            _repeatAt = DateTime.UtcNow.AddMilliseconds(400);
        }
        else if (_repeatButton != 0 && (now & _repeatButton) != 0 && DateTime.UtcNow >= _repeatAt)
        {
            pressed |= _repeatButton;
            repeat = true;
            _repeatAt = DateTime.UtcNow.AddMilliseconds(110);
        }
        else if ((now & _repeatButton) == 0) _repeatButton = 0;

        _repeating = repeat;
        if (pressed != 0) Press(pressed);
        _repeating = false;
    }

    /// <summary>This press is a held direction repeating (holding against the edge taps once, not on and on).</summary>
    private bool _repeating;

    /// <summary>Sees each press first; true when it used it (the floating mini player has the focus: see App).</summary>
    public Func<GamepadButtons, bool>? Intercept { get; set; }
    /// <summary>A move found nothing further that way (dx, dy); true when something took the focus (the mini player).</summary>
    public Func<int, int, bool>? EdgeReached { get; set; }

    /// <summary>Handle newly pressed buttons (public so it can be driven without a controller, e.g. in tests).</summary>
    public void Press(GamepadButtons pressed)
    {
        if (Intercept?.Invoke(pressed) == true) return;
        if (pressed.HasFlag(GamepadButtons.DPadUp)) Move(0, -1);
        if (pressed.HasFlag(GamepadButtons.DPadDown)) Move(0, +1);
        if (pressed.HasFlag(GamepadButtons.DPadLeft)) Move(-1, 0);
        if (pressed.HasFlag(GamepadButtons.DPadRight)) Move(+1, 0);
        if (pressed.HasFlag(GamepadButtons.A)) Activate();
        if (pressed.HasFlag(GamepadButtons.B)) { UiSounds.Play(UiSound.Back); Back?.Invoke(); FocusDefaultSoon(); }
        if (pressed.HasFlag(GamepadButtons.Y)) Refresh?.Invoke();
        if (pressed.HasFlag(GamepadButtons.X)) Options?.Invoke(Focused?.DataContext);
        if (pressed.HasFlag(GamepadButtons.LeftShoulder)) { UiSounds.Play(UiSound.Tab); SwitchPage?.Invoke(-1); FocusDefaultSoon(); }
        if (pressed.HasFlag(GamepadButtons.RightShoulder)) { UiSounds.Play(UiSound.Tab); SwitchPage?.Invoke(+1); FocusDefaultSoon(); }
        if (pressed.HasFlag(GamepadButtons.Menu)) Start?.Invoke();
    }

    private static GamepadButtons Lowest(GamepadButtons b) => (GamepadButtons)((ushort)b & -(ushort)b);

    public Control? Focused => _top.FocusManager?.GetFocusedElement() as Control;

    // ---- Spatial navigation ---------------------------------------------------------------------

    private void Move(int dx, int dy)
    {
        var focused = Focused;
        if (focused is null || !IsCandidate(focused)) { FocusDefault(); return; }

        // Left/right on a slider or dropdown changes its value instead of moving.
        if (dx != 0 && focused is Slider slider)
        {
            double step = slider.SmallChange > 0 ? slider.SmallChange : (slider.Maximum - slider.Minimum) / 20;
            double was = slider.Value;
            slider.Value = Math.Clamp(slider.Value + dx * step, slider.Minimum, slider.Maximum);
            MoveSound(slider.Value != was);
            return;
        }
        if (dx != 0 && focused is ComboBox combo && combo.ItemCount > 0)
        {
            int was = combo.SelectedIndex;
            combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + dx, 0, combo.ItemCount - 1);
            MoveSound(combo.SelectedIndex != was);
            return;
        }

        var from = RectOf(focused);
        if (from is null) { FocusDefault(); return; }
        // Stay inside the area you're in (sidebar or page). Only left/right crosses between them: left off the
        // page's edge goes to the sidebar, right from the sidebar goes to the page's main action.
        bool inSidebar = InSidebar(focused);
        Control? Best(IEnumerable<Control> pool) => pool.Where(c => c != focused)
            .Select(c => (c, score: Score(from.Value, RectOf(c)!.Value, dx, dy)))
            .Where(x => x.score < double.MaxValue)
            .OrderBy(x => x.score)
            .Select(x => x.c)
            .FirstOrDefault();
        var all = Candidates().ToList();
        var best = Best(all.Where(c => InSidebar(c) == inSidebar));
        if (best is null && dx != 0)
        {
            if (inSidebar && dx > 0) { FocusDefault(); MoveSound(true); return; }
            best = Best(all.Where(c => InSidebar(c) != inSidebar));
        }
        if (best is not null) { FocusOn(best); MoveSound(true); }
        else MoveSound(EdgeReached?.Invoke(dx, dy) == true);
    }

    /// <summary>Something moved, or there was nothing further that way.</summary>
    private void MoveSound(bool moved)
    {
        if (moved) UiSounds.Play(UiSound.Move);
        else if (!_repeating) UiSounds.Play(UiSound.Edge);
    }

    /// <summary>
    /// Lower is better; MaxValue = not in that direction. Prefers controls straight ahead (overlapping on
    /// the other axis), then the closest; sideways distance counts double so "down" doesn't jump columns.
    /// </summary>
    private static double Score(Rect from, Rect to, int dx, int dy)
    {
        const double eps = 2;
        double primary, overlapGap;
        if (dx != 0)
        {
            primary = dx > 0 ? to.Left - from.Right : from.Left - to.Right;
            if ((dx > 0 ? to.Center.X - from.Center.X : from.Center.X - to.Center.X) <= eps) return double.MaxValue;
            overlapGap = Math.Max(0, Math.Max(from.Top, to.Top) - Math.Min(from.Bottom, to.Bottom));
        }
        else
        {
            primary = dy > 0 ? to.Top - from.Bottom : from.Top - to.Bottom;
            if ((dy > 0 ? to.Center.Y - from.Center.Y : from.Center.Y - to.Center.Y) <= eps) return double.MaxValue;
            overlapGap = Math.Max(0, Math.Max(from.Left, to.Left) - Math.Min(from.Right, to.Right));
        }
        double centreOffset = dx != 0 ? Math.Abs(to.Center.Y - from.Center.Y) : Math.Abs(to.Center.X - from.Center.X);
        return Math.Max(0, primary) + overlapGap * 2 + centreOffset * 0.3 + (overlapGap > 0 ? 400 : 0);
    }

    private IEnumerable<Control> Candidates() =>
        (_top as Visual)!.GetVisualDescendants().OfType<Control>().Where(IsCandidate);

    private bool IsCandidate(Control c) =>
        c is Button or ToggleButton or Slider or ComboBox or ListBoxItem
        && c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled
        && c.Bounds.Width > 0 && c.Bounds.Height > 0
        && !(c is ListBoxItem && c.FindAncestorOfType<ComboBox>() is not null)
        && RectOf(c) is not null;

    private static bool InSidebar(Control c) =>
        c.GetVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("sidebar"));

    private Rect? RectOf(Control c)
    {
        var p = c.TranslatePoint(default, (Visual)_top);
        return p is { } pt ? new Rect(pt, c.Bounds.Size) : null;
    }

    private static void FocusOn(Control c)
    {
        c.Focus(NavigationMethod.Directional);
        c.BringIntoView();
    }

    /// <summary>Focus the page's main action: a control marked "focus-first" (couch mode marks the tile you were last
    /// on), else its first primary button, else the top-left control of the page.</summary>
    public void FocusDefault()
    {
        var all = Candidates().ToList();
        if (all.Count == 0) return;
        var content = all.Where(c => !InSidebar(c)).ToList(); // the page, not the sidebar
        var primary = content.FirstOrDefault(c => c.Classes.Contains("focus-first"))
                      ?? content.FirstOrDefault(c => c is Button b && b.Classes.Contains("primary"));
        // ("no-default": reachable, but never where the controller starts, e.g. couch mode's Search and Menu up top.)
        var pick = primary ?? content.Where(c => !c.Classes.Contains("no-default")).OrderBy(c => RectOf(c)!.Value.Top).ThenBy(c => RectOf(c)!.Value.Left).FirstOrDefault() ?? all[0];
        FocusOn(pick);
    }

    /// <summary>
    /// After a page change, focus once the new page is in place: now (if it's already laid out) and again
    /// after the page fade, in case focus was left on the old page or nowhere.
    /// </summary>
    public void FocusDefaultSoon()
    {
        Dispatcher.UIThread.Post(FocusDefault, DispatcherPriority.Loaded);
        DispatcherTimer.RunOnce(() =>
        {
            if (Focused is not { } f || !IsCandidate(f) || InSidebar(f)) FocusDefault();
        }, TimeSpan.FromMilliseconds(260));
    }

    private void Activate()
    {
        if (Focused is RadioButton or ToggleButton or ComboBox or ListBoxItem or Button { IsEffectivelyEnabled: true }) UiSounds.Play(UiSound.Select);
        switch (Focused)
        {
            case RadioButton r: r.IsChecked = true; break;
            case ToggleButton t: t.IsChecked = !(t.IsChecked ?? false); break;
            case ComboBox cb when cb.ItemCount > 0: cb.SelectedIndex = (cb.SelectedIndex + 1) % cb.ItemCount; break;
            case Button b when b.IsEffectivelyEnabled:
                if (b.Command is { } cmd) { if (cmd.CanExecute(b.CommandParameter)) cmd.Execute(b.CommandParameter); }
                else b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                FocusDefaultSoonIfLost();
                break;
            case ListBoxItem li: li.IsSelected = true; FocusDefaultSoon(); break;
            case null: FocusDefault(); break;
        }
    }

    /// <summary>If pressing a button hid it (Stream -> Connected, Close), don't leave focus nowhere.</summary>
    private void FocusDefaultSoonIfLost() => Dispatcher.UIThread.Post(() =>
    {
        if (Focused is not { } f || !IsCandidate(f)) FocusDefault();
    }, DispatcherPriority.Loaded);

    public void Dispose()
    {
        Disable();
        _buttonsOnly.Stop();
        _handheldButtons?.Dispose();
        _back?.Dispose();
    }
}
