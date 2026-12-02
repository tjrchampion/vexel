using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using XStream.App.ViewModels;

namespace XStream.App.Views;

public partial class ConsolesView : Controls.SectionedView
{
    public ConsolesView() => InitializeComponent();

    private ConsolesViewModel? _vm;

    /// <summary>The Accounts page's "Open in Devices": the PCs or PlayStations section.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.SectionRequested -= ScrollTo;
        _vm = DataContext as ConsolesViewModel;
        if (_vm is null) return;
        _vm.SectionRequested += ScrollTo;
        if (_vm.WantedSection.Length > 0) { Section = _vm.WantedSection; _vm.WantedSection = ""; }
    }

    private void ScrollTo(string section) => Section = section;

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
