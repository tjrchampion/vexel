using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class MainWindow : Window
{
    private const double TitleHeight = 38;

    /// <summary>No system frame: the page runs to the top of the window, with Vexel's own title bar over it
    /// (Windows and macOS; Linux keeps its window manager's frame).</summary>
    private static bool OwnChrome => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public MainWindow()
    {
        InitializeComponent();
        Shell.SlotChanged = PlacePage;
        // Keyboard equivalents of the controller shortcuts.
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (DataContext is not MainViewModel vm || vm.Party.MicButton.Choosing) return;
            // Esc in a text box with text in it clears the text (e.g. Cloud search), rather than going back.
            if (e.Key == Key.Escape && e.Source is TextBox { Text.Length: > 0 }) return;
            if (e.Key == Key.Escape) { vm.Back(); e.Handled = true; }
            else if (e.Key == Key.F11) { ToggleFullscreen?.Invoke(); e.Handled = true; }
            else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Tab) { vm.SwitchPage(+1); e.Handled = true; }
            else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Tab) { vm.SwitchPage(-1); e.Handled = true; }
        }, RoutingStrategies.Tunnel);

        // F9: a voice party's microphone, as in a stream (held, with push to talk on).
        bool f9 = false;
        // Keys a microphone button can be: chosen here, and (Linux) watched here.
        void MicKeys(KeyEventArgs e, bool down)
        {
            if (!XStream.Core.Input.KeyNames.TryParse(e.PhysicalKey.ToString(), out int code)) return;
            XStream.Core.Input.GlobalKeys.Focused(code, down);
            if ((DataContext as MainViewModel)?.Party.MicButton.Key(code, down) == true) e.Handled = true;
        }
        AddHandler(KeyDownEvent, (_, e) => MicKeys(e, true), RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => MicKeys(e, false), RoutingStrategies.Tunnel);
        Deactivated += (_, _) => XStream.Core.Input.GlobalKeys.LostFocus();
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Key.F9 && !f9) { f9 = true; (DataContext as MainViewModel)?.Party.MicKey("down"); } }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.F9) { f9 = false; (DataContext as MainViewModel)?.Party.MicKey("up"); } }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => { if (f9) { f9 = false; (DataContext as MainViewModel)?.Party.MicKey("up"); } };
        if (OwnChrome) UseOwnChrome();
    }

    private MainViewModel? _vm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        if (OwnChrome) ApplyChrome();
        ShowPage();
    }

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) ShowPage();
    }

    public ScreensaverView Saver => Screensaver;

    /// <summary>F11: switch the launcher between full screen and a window (saved as a setting).</summary>
    public Action? ToggleFullscreen { get; set; }

    /// <summary>It should be filling the screen (it goes back to that after being minimised or restored by the system).</summary>
    private bool _full;

    /// <summary>Full screen, or a window. On Windows the frame goes first: with Vexel's own title bar still claimed, a full-screen
    /// window can leave the taskbar or a strip of the desktop showing.</summary>
    public void SetFullScreen(bool full)
    {
        _full = full;
        if (full)
        {
            if (OperatingSystem.IsWindows())
            {
                if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
                ExtendClientAreaToDecorationsHint = false;
                SystemDecorations = SystemDecorations.None;
            }
            WindowState = WindowState.FullScreen;
            foreach (int ms in new[] { 150, 800 })
                Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (_full && WindowState == WindowState.FullScreen) Services.WindowFront.Cover(this); }, TimeSpan.FromMilliseconds(ms));
            return;
        }
        WindowState = WindowState.Normal;
        if (!OperatingSystem.IsWindows()) return;
        SystemDecorations = SystemDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ApplyChrome();
        RoundCorners();
    }

    /// <summary>Back from the taskbar as it was: full screen, or a window.</summary>
    public void Unminimise() => SetFullScreen(_full);

    /// <summary>The page on screen, unless the shell draws it (Home, the Store).</summary>
    private void ShowPage() => PageContent.Content = _vm is { Couch.IsPageTab: true } vm ? vm.CurrentPage : null;

    /// <summary>The page fills the gap the shell leaves, at a size that reads well: never smaller than drawn, bigger on a TV.</summary>
    private void PlacePage(Rect slot, double k)
    {
        if (Root.Bounds.Width <= 0 || slot.Width <= 0) return;
        double scale = Math.Max(1, k * 1.4);
        double side = Math.Max(0, 96 * k - 36 * scale); // pages' own 36 brings them in line with the top bar
        PageHost.Margin = new Thickness(side, slot.Y, side, Math.Max(0, Root.Bounds.Height - slot.Bottom));
        if (PageHost.LayoutTransform is not ScaleTransform t || Math.Abs(t.ScaleX - scale) > 0.001) PageHost.LayoutTransform = new ScaleTransform(scale, scale);
    }

    // ---- Borderless window ------------------------------------------------------------------------------------

    private void UseOwnChrome()
    {
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TitleHeight;
        // Windows: nothing of the system's (Vexel draws minimise / maximise / close). Mac: keep the traffic lights.
        ExtendClientAreaChromeHints = OperatingSystem.IsWindows()
            ? Avalonia.Platform.ExtendClientAreaChromeHints.NoChrome
            : Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
        // XSTREAM_DEMO_CAPTIONS=1 (testing): show the Windows buttons on a Mac too, for screenshots.
        CaptionButtons.IsVisible = OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("XSTREAM_DEMO_CAPTIONS") == "1";
        TitleBar.PointerPressed += OnTitlePressed;
        Opened += (_, _) => RoundCorners();
        ApplyChrome();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty) return;
        if (OwnChrome) ApplyChrome();
        // The system restored it as a window (from the taskbar, or Win+D): full screen again.
        if (_full && change.GetOldValue<WindowState>() == WindowState.Minimized && WindowState is WindowState.Normal or WindowState.Maximized)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_full && WindowState is WindowState.Normal or WindowState.Maximized) SetFullScreen(true); });
    }

    /// <summary>Lay out for the window state: the title bar goes away in full screen; maximised on Windows, the
    /// window hangs a few pixels off each edge of the screen, so the content is pulled back in.</summary>
    private void ApplyChrome()
    {
        if (TitleBar is null) return; // during InitializeComponent
        bool full = WindowState == WindowState.FullScreen;
        TitleBar.IsVisible = !full;
        Shell.TopInset = full ? 0 : TitleHeight - 8; // the top bar starts below the window's buttons
        Root.Margin = WindowState == WindowState.Maximized && OperatingSystem.IsWindows() ? OffScreenMargin : default;
        bool max = WindowState == WindowState.Maximized;
        MaxGlyph.Data = Geometry.Parse(max ? "M2.5,0.5 H9.5 V7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z" : "M0.5,0.5 H9.5 V9.5 H0.5 Z");
        ToolTip.SetTip(MaxButton, max ? "Restore" : "Maximise");
    }

    private void OnTitlePressed(object? sender, PointerPressedEventArgs e)
    {
        // Only the bar itself (not its buttons), left button.
        if (e.Source is not Grid || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) { ToggleMaximise(); e.Handled = true; return; }
        BeginMoveDrag(e);
        e.Handled = true;
    }

    private void ToggleMaximise()
    {
        if (WindowState == WindowState.FullScreen) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnMinimise(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximise(object? sender, RoutedEventArgs e) => ToggleMaximise();
    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>Windows 11: rounded corners and no 1-pixel frame line (Windows 10 windows are square either way).
    /// The Mac rounds its windows itself.</summary>
    private void RoundCorners()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == 0) return;
        try
        {
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            int none = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref none, sizeof(int));
        }
        catch { /* older Windows: square corners, as before */ }
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWA_BORDER_COLOR = 34, DWMWCP_ROUND = 2;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
