using Avalonia.Controls;
using Avalonia.Threading;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class ClipsView : UserControl
{
    public ClipsView()
    {
        InitializeComponent();
        // Rename: put the cursor in the name box, all of it selected, so typing replaces it.
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ClipsViewModel vm)
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(ClipsViewModel.IsRenaming) || !vm.IsRenaming) return;
                    Dispatcher.UIThread.Post(() => { RenameBox.Focus(); RenameBox.SelectAll(); }, DispatcherPriority.Loaded);
                };
        };
    }
}
