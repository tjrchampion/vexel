using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using XStream.App.ViewModels;

namespace XStream.App.Views;

/// <summary>
/// Couch mode's layout. It's drawn on a canvas 1920 wide (or taller, on a 16:10 screen) and scaled to fit the
/// window, so the type is the same size relative to the screen everywhere. Remembers the tile you were on so
/// the controller comes back to it after a panel or a stream.
/// </summary>
public partial class CouchView : UserControl
{
    private const double DesignWidth = 1920, MinDesignHeight = 1000;
    private Button? _last;
    private CouchViewModel? _vm;

    public CouchView()
    {
        InitializeComponent();
        Rows.AddHandler(GotFocusEvent, OnTileFocused, RoutingStrategies.Bubble);
        StoreArea.AddHandler(GotFocusEvent, OnStoreTileFocused, RoutingStrategies.Bubble);
        AddHandler(GotFocusEvent, OnTopFocused, RoutingStrategies.Bubble);
        Rows.ScrollChanged += (_, _) => UpdateFade();
        Rows.SizeChanged += (_, _) => UpdateFade();
        AddHandler(TextInputEvent, OnTextInput, RoutingStrategies.Tunnel);
        Rows.AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Bubble);
        LibraryArea.AddHandler(ContextRequestedEvent, OnContextRequested, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        Services.Theme.Changed += ApplyBackground;
        ApplyBackground();
        Services.UiSize.Changed += () => Fit(Bounds.Size);
        LayoutUpdated += (_, _) => ReportSlot();
    }

    /// <summary>Game art or a moving background, as chosen.</summary>
    private void ApplyBackground()
    {
        bool moving = Services.Theme.CouchBackground != "art";
        Ambient.IsVisible = moving;
        if (moving) Ambient.Kind = Services.Theme.CouchBackground;
        BackA.IsVisible = BackB.IsVisible = !moving;
        // The shade that keeps text readable over game art is lighter over the (already dark) moving ones.
        ShadeV.Opacity = moving ? 0.3 : 1;
        ShadeH.Opacity = moving ? 0.5 : 1;
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_AMBIENT_T") is { } t && double.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out double secs))
            Ambient.FixedTime = secs; // a still of one moment, for screenshots
        UpdatePause();
    }

    /// <summary>The moving background rests while nobody's looking: Vexel behind something, or a stream playing.</summary>
    private void UpdatePause() =>
        Ambient.Paused = TopLevel.GetTopLevel(this) is Window { IsActive: false } || _vm?.IsStreaming == true;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is Window w)
        {
            w.Activated += (_, _) => UpdatePause();
            w.Deactivated += (_, _) => UpdatePause();
        }
        UpdatePause();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.RowJumpRequested -= JumpRow;
            _vm.Home.JumpBackIn.CollectionChanged -= OnJumpBackInChanged;
            _vm.Home.Rows.CollectionChanged -= OnJumpBackInChanged;
        }
        _vm = DataContext as CouchViewModel;
        if (_vm is not null)
        {
            _vm.RowJumpRequested += JumpRow;
            _vm.Library.FilterShown += f => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                LibraryArea.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext == f)?.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
            _vm.Home.JumpBackIn.CollectionChanged += OnJumpBackInChanged;
            _vm.Home.Rows.CollectionChanged += OnJumpBackInChanged; // signed out there's no "Jump back in": the first row
            _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CouchViewModel.IsStreaming)) UpdatePause(); };
        }
    }

    /// <summary>The gap under the top bar (window units) and the scale, whenever they change: where pages go.</summary>
    public Action<Rect, double>? SlotChanged { get; set; }
    private Rect _slot;
    private double _k = 1, _topInset;

    /// <summary>Room at the top for the window's own buttons.</summary>
    public double TopInset { get => _topInset; set { _topInset = value; Fit(Bounds.Size); } }

    private void ReportSlot()
    {
        if (Slot.TranslatePoint(default, this) is not { } p || Slot.TranslatePoint(new Point(Slot.Bounds.Width, Slot.Bounds.Height), this) is not { } q) return;
        var r = new Rect(p, q);
        if (r == _slot) return;
        _slot = r;
        SlotChanged?.Invoke(r, _k);
    }

    /// <summary>A mouse over a shelf with more than fits: its arrows.</summary>
    private static void OnShelfOver(ScrollViewer sv, PointerEventArgs e) => sv.Classes.Set("more", sv.Extent.Width > sv.Viewport.Width + 1);

    static CouchView() => PointerEnteredEvent.AddClassHandler<ScrollViewer>((sv, e) => { if (sv.Classes.Contains("shelf")) OnShelfOver(sv, e); });

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Fit(e.NewSize);
    }

    private void Fit(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        // A small window gets a smaller canvas, so things stay big enough to read and fewer fit across.
        // Except on a handheld's own screen (held close, so more fits) and the TV it's plugged into (the same whatever its scaling).
        var (design, high) = Services.UiSize.Screen switch
        {
            Services.UiScreen.Handheld => (1840.0, 960.0),
            Services.UiScreen.Tv => (1720.0, 900.0),
            _ => size.Width < 1500 ? (1560.0, 880.0) : (DesignWidth, MinDesignHeight),
        };
        (design, high) = (design / Services.UiSize.Scale, high / Services.UiSize.Scale); // larger text: fewer fit, nothing overlaps
        double k = _k = Math.Min(size.Width / design, size.Height / high);
        TopBar.Margin = new Thickness(96, Math.Max(40, _topInset / k + 8), 96, 8);
        Scaler.LayoutTransform = new ScaleTransform(k, k);
        Board.Width = size.Width / k;
        Board.Height = size.Height / k;
    }

    /// <summary>The tile with focus becomes the one the controller returns to (GamepadNavigator looks for "focus-first").</summary>
    private void OnTileFocused(object? sender, GotFocusEventArgs e)
    {
        if (e.Source is not Button { } b || !b.Classes.Contains("ctile")) return;
        if (_last is not null && b != _last && !_placing) _moved = true;
        ShowBackdrop(ArtOf(b.DataContext));
        WatchArt(b.DataContext);
        _vm?.Spot(b.DataContext);
        // Its row goes to the top of the rows (the spotlight shrinks past the first row), after the navigator's own scroll.
        Avalonia.Threading.Dispatcher.UIThread.Post(() => SnapToRow(b), Avalonia.Threading.DispatcherPriority.Loaded);
        if (b == _last) return;
        _last?.Classes.Remove("focus-first");
        b.Classes.Add("focus-first");
        _last = b;
    }

    /// <summary>A game in the Store tab: its cover behind everything, as on Home.</summary>
    private void OnStoreTileFocused(object? sender, GotFocusEventArgs e)
    {
        if (e.Source is not Button { DataContext: StoreGameViewModel g } b || !b.Classes.Contains("ctile")) return;
        ShowBackdrop(g.Poster);
        WatchArt(g);
    }

    /// <summary>
    /// "Jump back in" fills a moment after couch mode opens, when the controller has already landed in whichever row was
    /// there first (the cloud, your consoles), and the rows above push it down the page. Until you've moved, start on
    /// your most recent game instead (or, signed out, the first game in the first row).
    /// </summary>
    private void OnJumpBackInChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_vm is not { ShowCouch: true, HasOverlay: false } || (_vm.Home.JumpBackIn.Count == 0 && _vm.Home.Rows.Count == 0)) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_moved) return;
            // The first row on screen is "Jump back in"; its first tile is the game you played last.
            var row = Rows.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault(r => r.Classes.Contains("crow") && r.IsEffectivelyVisible);
            var first = row?.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("ctile") && b.IsEffectivelyVisible);
            if (first is null) return;
            _placing = true;
            try { first.Focus(NavigationMethod.Directional); } finally { _placing = false; }
            Rows.Offset = default;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The controller or keyboard has moved focus since couch mode opened (not us placing it).</summary>
    private bool _moved, _placing;

    /// <summary>The top bar's Search or Menu (Up from the first row): the spotlight full again, the rows at the top.</summary>
    private void OnTopFocused(object? sender, GotFocusEventArgs e)
    {
        if (e.Source is not Button { } b || !b.Classes.Contains("ctop") || _vm is null) return;
        _vm.SpotCompact = false;
        ScrollRowsTo(0);
    }

    /// <summary>
    /// The focused tile's row moves to the top of the rows area, so it's whole (art never cut off at the bottom): on the
    /// first row with the full spotlight, past it with the compact one, which leaves room for two whole rows.
    /// </summary>
    private void SnapToRow(Button tile)
    {
        if (_vm is null) return;
        var rows = Rows.GetVisualDescendants().OfType<ItemsControl>().Where(r => r.Classes.Contains("crow") && r.IsEffectivelyVisible).ToList();
        int index = rows.FindIndex(r => tile.GetVisualAncestors().Contains(r));
        if (index < 0) return;
        _vm.SpotCompact = index > 0;
        if (index == 0) { ScrollRowsTo(0); return; }
        // The row's shelf, less its title above it.
        var shelf = rows[index].FindAncestorOfType<ScrollViewer>();
        if (shelf is null || Rows.Content is not Visual content) return;
        double top = shelf.TranslatePoint(default, content)?.Y ?? 0;
        ScrollRowsTo(Math.Max(0, top - RowTitleHeight));
    }

    /// <summary>A row's title and the gap above its tiles (couch mode's row heading at 38 px).</summary>
    private const double RowTitleHeight = 66;

    private Avalonia.Threading.DispatcherTimer? _scroll;

    /// <summary>Scrolls the rows to <paramref name="y"/> over a quarter of a second, easing out (it may change on the way:
    /// the spotlight's resize changes how far there is to scroll).</summary>
    private void ScrollRowsTo(double y)
    {
        _scroll?.Stop();
        double from = Rows.Offset.Y, started = Environment.TickCount64;
        const double ms = 260;
        _scroll = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(15), Avalonia.Threading.DispatcherPriority.Render, (_, _) =>
        {
            double t = Math.Clamp((Environment.TickCount64 - started) / ms, 0, 1), e = 1 - Math.Pow(1 - t, 3);
            double max = Math.Max(0, Rows.Extent.Height - Rows.Viewport.Height);
            Rows.Offset = new Vector(Rows.Offset.X, Math.Clamp(from + (y - from) * e, 0, max));
            if (t >= 1) _scroll?.Stop();
        });
        _scroll.Start();
    }

    private static readonly IBrush Fade = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Colors.Black, 0), new GradientStop(Colors.Black, 0.84), new GradientStop(Colors.Transparent, 1) },
    };

    /// <summary>More rows below: the bottom of the rows fades out instead of cutting through a row's art. At the end, no fade.</summary>
    private void UpdateFade()
    {
        bool more = Rows.Offset.Y < Rows.Extent.Height - Rows.Viewport.Height - 2;
        var want = more ? Fade : null;
        if (!ReferenceEquals(Rows.OpacityMask, want)) Rows.OpacityMask = want;
    }

    /// <summary>A tile's picture for the backdrop: the console's game, the game's art, the cloud game's poster.</summary>
    private static Avalonia.Media.IImage? ArtOf(object? item) => item switch
    {
        ConsoleItemViewModel c => c.GameArt,
        ViewModels.Home.HomeTileViewModel t => t.Art,
        RecentGameViewModel g => g.Art,
        CloudGameViewModel t => t.Poster,
        StoreGameViewModel s => s.Poster,
        _ => null,
    };

    private System.ComponentModel.INotifyPropertyChanged? _watched;

    /// <summary>The focused tile's art may still be downloading: show it in the backdrop when it arrives.</summary>
    private void WatchArt(object? item)
    {
        if (_watched is not null) _watched.PropertyChanged -= OnWatchedChanged;
        _watched = item as System.ComponentModel.INotifyPropertyChanged;
        if (_watched is not null) _watched.PropertyChanged += OnWatchedChanged;
    }

    private void OnWatchedChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "Art" or "GameArt" or "Poster" && sender == _watched)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (sender == _watched) ShowBackdrop(ArtOf(sender)); });
    }

    private bool _backAFront;
    private Avalonia.Media.IImage? _backdrop;

    /// <summary>Crossfades the backdrop to a picture (or away, for a tile without one, so the old game doesn't linger).</summary>
    private void ShowBackdrop(Avalonia.Media.IImage? art)
    {
        if (ReferenceEquals(art, _backdrop)) return;
        _backdrop = art;
        var (front, back) = _backAFront ? (BackB, BackA) : (BackA, BackB);
        _backAFront = !_backAFront;
        if (art is not null) { front.Source = art; front.Opacity = 1; }
        back.Opacity = 0;
    }

    /// <summary>Right-click (or the menu key) on a tile: its options, as X does on a controller.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var tile = (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        if (tile?.DataContext is null || _vm is null) return;
        _vm.ShowOptions(tile.DataContext);
        e.Handled = true;
    }

    /// <summary>A real keyboard types into the search too.</summary>
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        if (_vm is not { Typing: true } || string.IsNullOrEmpty(e.Text)) return;
        foreach (char ch in e.Text) if (ch == ' ') _vm.Space(); else if (!char.IsControl(ch)) _vm.TypeCommand.Execute(ch.ToString());
        e.Handled = true;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Typing)
        {
            if (e.Key == Key.Back) { _vm.Backspace(); e.Handled = true; }
            return; // letters arrive as text input; arrows, Enter and Escape navigate as usual
        }
        // Keyboard: X for options (like the controller), F1 / the menu key for the menu.
        if (e.Key == Key.X && !_vm.HasOverlay && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Control { DataContext: { } item })
        { _vm.ShowOptions(item); e.Handled = true; }
        else if (e.Key == Key.F1) { _vm.ToggleMenu(); e.Handled = true; }
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs e) => _vm?.CloseOverlaysCommand.Execute(null);

    /// <summary>LB / RB: to the row above or below (its first tile, or the one you were on in it).</summary>
    private void JumpRow(int delta)
    {
        // Every row on screen, top to bottom ("crow": jump back in, each device's games, cloud, consoles, friends).
        var rows = Rows.GetVisualDescendants().OfType<ItemsControl>().Where(r => r.Classes.Contains("crow") && r.IsEffectivelyVisible).ToArray();
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        int at = Array.FindIndex(rows, r => focused is not null && (focused == r || focused.GetVisualAncestors().Contains(r)));
        if (at < 0) at = delta > 0 ? -1 : rows.Length;
        for (int i = at + delta; i >= 0 && i < rows.Length; i += delta)
        {
            var tiles = rows[i].GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("ctile")).ToList();
            if (tiles.Count == 0) continue;
            var pick = tiles.FirstOrDefault(b => b == _last) ?? tiles[0];
            pick.Focus(NavigationMethod.Directional);
            pick.BringIntoView();
            return;
        }
    }
}
