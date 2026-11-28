using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class ConsolesView : UserControl
{
    public ConsolesView()
    {
        InitializeComponent();
        // Esc in the games search clears it (instead of the launcher's Back).
        LibrarySearch.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && DataContext is ConsolesViewModel { IsSearching: true } vm) { vm.ClearSearchCommand.Execute(null); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    private ConsolesViewModel? _vm;

    /// <summary>The Accounts page's "Open in Devices": scroll to the PCs or PlayStations section once the page is in place.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.SectionRequested -= ScrollTo;
        _vm = DataContext as ConsolesViewModel;
        if (_vm is not null) _vm.SectionRequested += ScrollTo;
    }

    private void ScrollTo(string section) => Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        (section == "ps" ? PsSection : PcSection).BringIntoView(), TimeSpan.FromMilliseconds(220));

    /// <summary>A game tile's menu: copy launch options that go straight into that game (for Steam, Playnite, a desktop shortcut).</summary>
    private async void CopyShortcut(object? sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not RecentGameViewModel game || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(game.ShortcutOptions);
        if (DataContext is ConsolesViewModel vm) vm.ShowShortcutCopied(game.Name);
    }

    /// <summary>A game tile's menu: a tile in Steam's library that starts this game on the console and streams it.</summary>
    private async void AddGameToSteam(object? sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not RecentGameViewModel game || DataContext is not ConsolesViewModel vm || vm.GamesConsole is not { } c) return;
        vm.Say(await Services.SteamLibrary.AddGameAsync(c.Name, game.ProductId, game.Name, game.ArtPath));
    }

    /// <summary>A console card's menu: a tile in Steam's library that streams this console.</summary>
    private async void AddConsoleToSteam(object? sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.DataContext is not ConsoleItemViewModel c || DataContext is not ConsolesViewModel vm) return;
        vm.Say(await Services.SteamLibrary.AddConsoleAsync(c.Name));
    }
}
