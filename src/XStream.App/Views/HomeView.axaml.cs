using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels.Home;

namespace XStream.App.Views;

public partial class HomeView : UserControl
{
    static HomeView()
    {
        // One card selected at a time, as on a console: the mouse moving onto a game or device card selects it, so the
        // pointer's card and the controller's (or keyboard's) are never two different ones lit up together.
        InputElement.PointerEnteredEvent.AddClassHandler<Button>((b, _) =>
        {
            if ((b.Classes.Contains("hometile") || b.Classes.Contains("device")) && !b.IsFocused && b.IsEffectivelyEnabled
                && Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<HomeView>(b) is not null)
                b.Focus(NavigationMethod.Pointer);
        });
    }

    public HomeView()
    {
        InitializeComponent();
        // XSTREAM_DEMO_HOME_SCROLL=900 (testing): start scrolled down, so a screenshot shows the lower rows.
        if (double.TryParse(System.Environment.GetEnvironmentVariable("XSTREAM_DEMO_HOME_SCROLL"), out double y))
            Avalonia.Threading.DispatcherTimer.RunOnce(() => Scroller.Offset = new Avalonia.Vector(0, y), System.TimeSpan.FromSeconds(4));
        // XSTREAM_DEMO_HOME_HOVER="Game title" (testing): give that game's visible tiles their hover look (zoom,
        // ring and glow), for a screenshot.
        if (System.Environment.GetEnvironmentVariable("XSTREAM_DEMO_HOME_HOVER") is { Length: > 0 } hover)
            Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                foreach (var tile in System.Linq.Enumerable.OfType<Button>(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(this)))
                {
                    if (!tile.Classes.Contains("hometile") || !tile.IsEffectivelyVisible || (tile.DataContext as HomeTileViewModel)?.Title != hover) continue;
                    tile.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1.03)");
                    foreach (var ring in System.Linq.Enumerable.OfType<Border>(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(tile)))
                        if (ring.Classes.Contains("ring"))
                        {
                            ring.BorderBrush = (Avalonia.Media.IBrush?)this.FindResource("Accent");
                            ring.BoxShadow = Avalonia.Media.BoxShadows.Parse($"0 0 24 4 #B3{XStream.App.Services.Theme.AccentColor.R:X2}{XStream.App.Services.Theme.AccentColor.G:X2}{XStream.App.Services.Theme.AccentColor.B:X2}");
                        }
                }
            }, System.TimeSpan.FromSeconds(4.5));
    }

    // The banner stays on its game while the pointer is over it.
    private void OnHeroEnter(object? sender, PointerEventArgs e) { if (DataContext is HomeViewModel vm) vm.HoldHero = true; }
    private void OnHeroLeave(object? sender, PointerEventArgs e) { if (DataContext is HomeViewModel vm) vm.HoldHero = false; }
}
