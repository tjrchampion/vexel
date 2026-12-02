using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        AddHandler(GotFocusEvent, (_, e) => ShowHelp(e.Source), RoutingStrategies.Bubble);
        AddHandler(PointerMovedEvent, (_, e) => ShowHelp(e.Source), RoutingStrategies.Bubble);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is SettingsViewModel vm) vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SettingsViewModel.Section)) { Page.Offset = default; Help.Text = ""; } };
        };
    }

    /// <summary>What the setting you're on does: the description kept (hidden) on its line.</summary>
    private void ShowHelp(object? source)
    {
        var row = (source as Visual)?.GetSelfAndVisualAncestors().OfType<Grid>().FirstOrDefault(g => g.Classes.Contains("row"));
        var text = row?.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Classes.Contains("caption") && !t.Classes.Contains("faint"))?.Text;
        if (row is not null && Help.Text != text) Help.Text = text;
    }

    private async void Copy(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clip) await clip.SetTextAsync(text);
    }

    private void CopyTarget(object? sender, RoutedEventArgs e) { if (DataContext is SettingsViewModel vm) Copy(vm.ShortcutTarget); }
    private void CopyOptions(object? sender, RoutedEventArgs e) { if (DataContext is SettingsViewModel vm) Copy(vm.ShortcutOptions); }
}
