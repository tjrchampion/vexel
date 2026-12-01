using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class AddAppView : UserControl
{
    public AddAppView() => InitializeComponent();

    /// <summary>A click outside the card closes it.</summary>
    private void OnBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as AddAppViewModel)?.Close();
}
