using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class QuickMenuView : UserControl
{
    public QuickMenuView() => InitializeComponent();

    /// <summary>A click outside the panel closes it.</summary>
    private void OnBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as QuickMenuViewModel)?.Close();
}
