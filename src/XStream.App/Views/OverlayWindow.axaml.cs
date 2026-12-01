using Avalonia;
using Avalonia.Controls;
using XStream.App.Services;

namespace XStream.App.Views;

/// <summary>
/// The quick menu over a game that's running on this computer. Windows composes always-on-top windows over games in
/// borderless and (with Windows' fullscreen optimisations, the default) most "exclusive" full-screen modes, so the game
/// keeps running, at its resolution, underneath. It either takes the front while it's open (the game ignores the
/// controller meanwhile) or, if you'd rather, never takes it (the game keeps the front and never pauses).
/// </summary>
public partial class OverlayWindow : Window
{
    private IntPtr _gameWindow;

    public OverlayWindow()
    {
        InitializeComponent();
        // Escape closes it (B on the controller goes through Vexel's navigator).
        KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { (DataContext as ViewModels.QuickMenuViewModel)?.Close(); e.Handled = true; } };
    }

    /// <summary>
    /// Can the menu be shown over games here? Windows, and Linux desktops (an always-on-top window); not on a Mac
    /// (full-screen games are in their own space) or in Steam's Game Mode (gamescope shows one app at a time).
    /// </summary>
    public static bool Supported => OperatingSystem.IsWindows()
        || (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("gamescope", StringComparison.OrdinalIgnoreCase) != true);

    /// <summary>Covers the screen the game is on and shows over it.</summary>
    public void ShowOverGame(Window main, bool keepGameInFront)
    {
        _gameWindow = WindowFront.Foreground();
        var screen = Screens.ScreenFromWindow(main) ?? Screens.Primary;
        if (screen is not null)
        {
            Position = screen.Bounds.Position;
            Width = screen.Bounds.Width / screen.Scaling;
            Height = screen.Bounds.Height / screen.Scaling;
        }
        if (keepGameInFront)
        {
            ShowActivated = false;
            Show();
            WindowFront.MakeOverlay(this, noActivate: true);
            WindowFront.ShowWithoutActivating(this);
        }
        else
        {
            Show();
            WindowFront.MakeOverlay(this, noActivate: false);
            WindowFront.Bring(this);
        }
    }

    /// <summary>Hides it and gives the front back to the game (unless the menu switched to something else).</summary>
    public void HideOverGame(bool giveBack)
    {
        Hide();
        if (giveBack) WindowFront.Restore(_gameWindow);
        _gameWindow = IntPtr.Zero;
    }
}
