using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using XStream.App.Services;
using XStream.App.ViewModels;

namespace XStream.App.Views;

/// <summary>A notification over a game running on this computer: a small window in the corner, always on top, that never
/// takes the front or the controller (see <see cref="OverlayWindow"/>). Nothing goes into the game.</summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _hide;

    public ToastWindow()
    {
        InitializeComponent();
        _hide = new DispatcherTimer(TimeSpan.FromSeconds(6), DispatcherPriority.Normal, (_, _) => { _hide!.Stop(); Hide(); });
        _hide.Stop();
    }

    public void ShowOverGame(Window main, Notification n)
    {
        DataContext = n;
        if ((Screens.ScreenFromWindow(main) ?? Screens.Primary) is { } s)
            Position = new PixelPoint(s.Bounds.Right - (int)((Width + 28) * s.Scaling), s.Bounds.Y + (int)(28 * s.Scaling));
        if (!IsVisible) Show();
        WindowFront.MakeOverlay(this, noActivate: true);
        WindowFront.ShowWithoutActivating(this);
        _hide.Stop();
        _hide.Start();
    }
}
