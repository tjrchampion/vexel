using Avalonia.Controls;
using Avalonia.Input;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class StoreView : UserControl
{
    public StoreView() => InitializeComponent();

    /// <summary>A click beside a game's details closes them.</summary>
    private void OnPanelBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as StoreViewModel)?.ClosePanel();

    private void OnBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as StoreViewModel)?.CloseDetail();
}
