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
    }

    private void Size() => Scaler.LayoutTransform = new Avalonia.Media.ScaleTransform(Services.UiSize.Scale, Services.UiSize.Scale);

    /// <summary>A click outside the panel closes it.</summary>
    private void OnBackdrop(object? sender, PointerPressedEventArgs e) => (DataContext as QuickMenuViewModel)?.Close();
}
