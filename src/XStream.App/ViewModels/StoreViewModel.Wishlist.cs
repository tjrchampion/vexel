using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Local;
using XStream.Core.Market;

namespace XStream.App.ViewModels;

/// <summary>The wishlist: its own category, the button on a game's prices, and the look at prices every few hours.</summary>
public sealed partial class StoreViewModel
{
    private DispatcherTimer? _watch;
    private bool _checking;
    public Wishlist Wishlist { get; } = new(Demo is null ? null : Path.Combine(Path.GetTempPath(), "vexel-demo-wishlist.json"));

    public bool IsWishlist => Category.Key == StoreCatalog.WishlistKey && !Searching;
    /// <summary>The game whose prices are open is on it.</summary>
    public bool OnWishlist => Selected is { } s && Wishlist.Find(s.Id) is not null;
    public string WishText => OnWishlist ? "On your wishlist" : "Add to wishlist";
    public string AlertText => Selected is { } s && Wishlist.Find(s.Id) is { } g ? "Tell me: " + Wishlist.Name(g.Alert).ToLowerInvariant() : "";
    /// <summary>A price came down (set by the shell: the bell).</summary>
    public Action<WishedGame, ItadDeal>? PriceDropped { get; set; }

    private void SyncWish()
    {
        OnPropertyChanged(nameof(OnWishlist));
        OnPropertyChanged(nameof(WishText));
        OnPropertyChanged(nameof(AlertText));
    }

    [RelayCommand]
    private void ToggleWish()
    {
        if (Selected is not { } s) return;
        if (OnWishlist) Wishlist.Remove(s.Id);
        else if (!Wishlist.Add(s.Id, s.Title, s.ArtUrl, s.Best?.Price, DateTimeOffset.UtcNow)) DetailError = $"The wishlist is full ({Wishlist.Max} games).";
        SyncWish();
        if (IsWishlist) _ = ReloadAsync();
    }

    /// <summary>The next of: any drop, half price, 75% off, lowest ever, never.</summary>
    [RelayCommand]
    private void NextAlert()
    {
        if (Selected is not { } s || Wishlist.Find(s.Id) is not { } g) return;
        Wishlist.SetAlert(s.Id, (PriceAlert)(((int)g.Alert + 1) % Enum.GetValues<PriceAlert>().Length));
        SyncWish();
    }

    private async Task WishlistAsync(Itad itad, CancellationToken ct)
    {
        Heading = "Wishlist";
        Rows.Clear();
        HasMore = false;
        var wished = Wishlist.Games.OrderByDescending(g => g.Added).ToList();
        if (wished.Count == 0) { Games.Clear(); Error = "Nothing on your wishlist yet. Open a game here and choose Add to wishlist, or bring your Steam one over."; return; }
        var prices = (await itad.PricesAsync(wished.Select(g => g.Id).Order().ToList(), Country, _shopIds ?? [], ct)).ToDictionary(p => p.Id);
        if (ct.IsCancellationRequested) return;
        var games = wished.Select(g => new StoreGameViewModel(g.Id, g.Title, g.Art)
        {
            Best = prices.TryGetValue(g.Id, out var p) ? StoreRules.Offers(p.Deals, StoreRules.Current).FirstOrDefault() : null,
        }).OrderByDescending(g => g.Best?.Cut ?? -1).ToList();
        SeeCurrency(games.FirstOrDefault(g => g.Best is not null)?.Best?.Price.Currency);
        Show(games, replace: true);
    }

    [ObservableProperty] public partial bool Importing { get; set; }
    [ObservableProperty] public partial string ImportNote { get; set; } = "";
    public bool CanImport => SteamWishlist.Account(XStream.Core.Steam.SteamShortcuts.SteamRoots()) is not null;

    [RelayCommand]
    private async Task ImportSteamAsync()
    {
        if (Importing || SteamWishlist.Account(XStream.Core.Steam.SteamShortcuts.SteamRoots()) is not { } account) return;
        Importing = true;
        ImportNote = "Reading your Steam wishlist…";
        try
        {
            var games = await SteamWishlist.ReadAsync(account);
            int before = Wishlist.Games.Count;
            foreach (var (id, title) in games) if (!Wishlist.Add(id, title, null, null, DateTimeOffset.UtcNow)) break;
            int added = Wishlist.Games.Count - before;
            ImportNote = added == 0 ? "Everything on it is here already." : added == 1 ? "Added 1 game." : $"Added {added} games.";
            await ReloadAsync();
        }
        catch (MarketException e) { ImportNote = e.Message; }
        finally { Importing = false; }
    }

    /// <summary>Starts watching: a few minutes after Vexel opens, then now and then (the list says when it's due).</summary>
    public void WatchPrices()
    {
        if (Demo is not null || _watch is not null) return;
        _watch = new DispatcherTimer(TimeSpan.FromMinutes(Random.Shared.Next(4, 9)), DispatcherPriority.Background, (_, _) => _ = CheckPricesAsync());
        _watch.Start();
    }

    private async Task CheckPricesAsync()
    {
        if (_checking || !Wishlist.Due(DateTimeOffset.UtcNow) || Client() is not { } itad) return;
        _checking = true;
        try
        {
            await EnsureShopsAsync(itad, default);
            var prices = await itad.PricesAsync(Wishlist.Games.Where(g => g.Alert != PriceAlert.Off).Select(g => g.Id).Order().ToList(), Country, _shopIds ?? []);
            foreach (var (game, deal) in Wishlist.Checked(prices.Select(p => (p.Id, StoreRules.Offers(p.Deals, StoreRules.Current).FirstOrDefault(), p.HistoryLow?.All)), DateTimeOffset.UtcNow))
            {
                StreamLauncher.Trace($"Wishlist: {game.Title} is down");
                PriceDropped?.Invoke(game, deal);
            }
        }
        catch (MarketException e) { StreamLauncher.Trace("Wishlist: " + e.Message); } // next time
        finally { _checking = false; }
    }

    /// <summary>A wishlisted game's prices (from the bell).</summary>
    public void OpenWished(WishedGame g) => OpenCommand.Execute(new StoreGameViewModel(g.Id, g.Title, g.Art));
}
