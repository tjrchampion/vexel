using Avalonia.Controls;
using Avalonia.Data;

namespace XStream.App.Views;

/// <summary>The "Connect your Xbox account" card. Hides itself (taking no room in a StackPanel) while the account is connected.</summary>
public partial class XboxConnectCard : UserControl
{
    public XboxConnectCard()
    {
        InitializeComponent();
        this[!IsVisibleProperty] = new Binding(nameof(ViewModels.AccountItemViewModel.ShowCard)) { FallbackValue = false };
    }
}
