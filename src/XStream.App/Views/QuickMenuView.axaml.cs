using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class QuickMenuView : UserControl
{
    public QuickMenuView()
    {
        InitializeComponent();
        Services.UiSize.Changed += Size;
        Size();
        WifiPassword.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || DataContext is not QuickMenuViewModel vm) return;
            vm.Wifi.JoinCommand.Execute(null);
            e.Handled = true;
        };
        // After the controller's own placing of the focus, which only knows buttons.
        DataContextChanged += (_, _) =>
        {
            if (_wifi is not null) _wifi.TypingStarted -= FocusPassword;
            _wifi = (DataContext as QuickMenuViewModel)?.Wifi;
            if (_wifi is not null) _wifi.TypingStarted += FocusPassword;
        };
    }

    private WifiViewModel? _wifi;
    private void FocusPassword() => Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (IsEffectivelyVisible && _wifi is { Typing: true }) WifiPassword.Focus(); }, TimeSpan.FromMilliseconds(320));

    private void Size() => Scaler.LayoutTransform = new Avalonia.Media.ScaleTransform(Services.UiSize.Panel, Services.UiSize.Panel);

    /// <summary>A click outside the panel closes it.</summary>
    private void OnBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as QuickMenuViewModel)?.Close();
}
