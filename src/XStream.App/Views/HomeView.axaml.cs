using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels.Home;

namespace XStream.App.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        // XSTREAM_DEMO_HOME_SCROLL=900 (testing): start scrolled down, so a screenshot shows the lower rows.
        if (double.TryParse(System.Environment.GetEnvironmentVariable("XSTREAM_DEMO_HOME_SCROLL"), out double y))
            Avalonia.Threading.DispatcherTimer.RunOnce(() => Scroller.Offset = new Avalonia.Vector(0, y), System.TimeSpan.FromSeconds(4));
    }

    // The banner stays on its game while the pointer is over it.
    private void OnHeroEnter(object? sender, PointerEventArgs e) { if (DataContext is HomeViewModel vm) vm.HoldHero = true; }
    private void OnHeroLeave(object? sender, PointerEventArgs e) { if (DataContext is HomeViewModel vm) vm.HoldHero = false; }
}
