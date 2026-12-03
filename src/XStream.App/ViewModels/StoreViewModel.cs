using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Local;
using XStream.Core.Market;

namespace XStream.App.ViewModels;

/// <summary>A game on the store page: its cover, and the cheapest price this computer can use.</summary>
public sealed partial class StoreGameViewModel(string id, string title, string? art) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string? ArtUrl { get; } = art;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPoster))] public partial Bitmap? Poster { get; set; }
    public bool HasPoster => Poster is not null;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PriceText), nameof(RegularText), nameof(CutText), nameof(HasCut), nameof(ShopText), nameof(HasPrice))]
    public partial ItadDeal? Best { get; set; }
    public bool HasPrice => Best is not null;
    public string PriceText => Best is { } b ? Money.Format(b.Price) : "";
    public string RegularText => Best is { Cut: > 0 } b ? Money.Format(b.Regular) : "";
    public bool HasCut => Best is { Cut: > 0 };
    public string CutText => Best is { Cut: > 0 } b ? $"-{b.Cut}%" : "";
    public string ShopText => Best is { } b ? b.Shop.Name : "Not sold for this computer";
    /// <summary>Installed on this computer already.</summary>
    [ObservableProperty] public partial bool Installed { get; set; }
}

/// <summary>A category in the store's list of them (lit when it's the one showing).</summary>
public sealed partial class StoreCategoryItem(StoreCategory category) : ObservableObject
{
    public StoreCategory Category { get; } = category;
    public string Icon => Category.Icon;
    [ObservableProperty] public partial string Label { get; set; } = category.Name;
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>One of the store's filters (Store, Price, Discount, Rating, Sort): pressing it moves to its next choice.</summary>
public sealed partial class StoreFilterItem(string name, string icon, IReadOnlyList<StoreChoice> choices) : ObservableObject
{
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public IReadOnlyList<StoreChoice> Choices { get; set; } = choices;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Choice), nameof(IsSet))] public partial int Index { get; set; }
    public StoreChoice Choice => Choices[Math.Clamp(Index, 0, Choices.Count - 1)];
    /// <summary>Not on its first choice ("Every store", "Any price"…).</summary>
    public bool IsSet => Index > 0;
    [ObservableProperty] public partial string Label { get; set; } = choices[0].Name;
    /// <summary>Every choice, for the filters panel (the one in use lit).</summary>
    public ObservableCollection<StoreChoiceItem> Options { get; } = [];

    public void SyncOptions(string? currency)
    {
        if (Options.Count != Choices.Count) { Options.Clear(); for (int i = 0; i < Choices.Count; i++) Options.Add(new StoreChoiceItem(this, i)); }
        for (int i = 0; i < Options.Count; i++) { Options[i].Label = Choices[i].Label(currency); Options[i].IsOn = i == Index; }
    }
}

/// <summary>One choice in the filters panel ("Under £10", "Steam").</summary>
public sealed partial class StoreChoiceItem(StoreFilterItem filter, int index) : ObservableObject
{
    public StoreFilterItem Filter { get; } = filter;
    public int Index { get; } = index;
    [ObservableProperty] public partial string Label { get; set; } = "";
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>A row of the Featured view: one category's first games, and "See all".</summary>
public sealed partial class StoreRowViewModel(StoreCategory category, string title) : ObservableObject
{
    public StoreCategory Category { get; } = category;
    [ObservableProperty] public partial string Title { get; set; } = title;
    public ObservableCollection<StoreGameViewModel> Games { get; } = [];
    [ObservableProperty] public partial bool Loading { get; set; } = true;
    [ObservableProperty] public partial bool Empty { get; set; }
}

/// <summary>One shop's price in a game's details.</summary>
public sealed class StoreOfferViewModel(ItadDeal deal, bool cheapest)
{
    public ItadDeal Deal { get; } = deal;
    public string Shop => Deal.Shop.Name;
    public string Price => Money.Format(Deal.Price);
    public string Regular => Deal.Cut > 0 ? Money.Format(Deal.Regular) : "";
    public bool HasCut => Deal.Cut > 0;
    public string Cut => Deal.Cut > 0 ? $"-{Deal.Cut}%" : "";
    public bool IsCheapest { get; } = cheapest;
    /// <summary>"Steam key · Windows, Linux · voucher SAVE10 · ends 12 Dec"</summary>
    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (StoreRules.Launcher(Deal) is { } l && !Shop.Contains(l.Split(' ')[0], StringComparison.OrdinalIgnoreCase)) parts.Add($"Plays in {l}");
            if (Deal.Platforms is { Count: > 0 } p) parts.Add(string.Join(", ", p.Select(x => x.Name)));
            if (!string.IsNullOrEmpty(Deal.Voucher)) parts.Add($"code {Deal.Voucher}");
            if (Deal.Expiry is { } e) parts.Add($"sale ends {e.LocalDateTime:d MMM}");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// The Store: prices for PC games across the stores (Steam, the Microsoft Store, Epic, GOG, Humble, Fanatical, Green
/// Man Gaming, Ubisoft, EA and more, from IsThereAnyDeal), cheapest first, for the stores whose games run on this
/// computer. Categories (Featured rows of the best deals, all-time lows, new releases, top rated, cheap, free, ending
/// soon, and genres), filters (store, price, discount, Steam rating, sort) and search across every store. Buying happens
/// at the store (IsThereAnyDeal's link to it, as given); after that, Steam installs the game straight from here and the
/// other stores' apps open on their library. Shared by the Store page and couch mode's Store tab.
/// </summary>
public sealed partial class StoreViewModel : ObservableObject
{
    private const int RowSize = 18, PageSize = 60;
    private readonly SettingsStore _settings;
    private readonly Func<IReadOnlyList<InstalledGame>> _installed;
    private readonly string _artDir = Path.Combine(XStream.Core.Config.AppPaths.Art, "store");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private Itad? _itad;
    private string? _keyUsed;
    private IReadOnlyList<ItadShop>? _allShops;
    private IReadOnlyList<int>? _shopIds;
    private int _nextOffset;
    private CancellationTokenSource? _loadCts;
    private DispatcherTimer? _searchDebounce;
    private bool _opened;
    /// <summary>The currency prices come in (from the first price seen), for "Under £10".</summary>
    private string? _currency;

    public StoreViewModel(SettingsStore settings, Func<IReadOnlyList<InstalledGame>> installed)
    {
        _settings = settings;
        _installed = installed;
        foreach (var c in StoreCatalog.Categories)
        {
            var item = new StoreCategoryItem(c) { IsOn = c.Key == StoreCatalog.FeaturedKey };
            Categories.Add(item);
            (c.Key.StartsWith("tag:", StringComparison.Ordinal) ? Genres : MainCategories).Add(item);
        }
        Filters = [ShopFilter, PriceFilter, DiscountFilter, RatingFilter, SortFilter];
    }

    // ---- What's showing ----

    public ObservableCollection<StoreCategoryItem> Categories { get; } = [];
    /// <summary>The bar's categories (Featured, Best deals…); genres are in the pull-out panel.</summary>
    public ObservableCollection<StoreCategoryItem> MainCategories { get; } = [];
    public ObservableCollection<StoreCategoryItem> Genres { get; } = [];
    /// <summary>A genre is showing: the bar's Genres button is lit and says which.</summary>
    public bool IsGenre => Category.Key.StartsWith("tag:", StringComparison.Ordinal);
    public string GenreButton => IsGenre ? Category.Name : "Genres";

    // ---- The pull-out panel: genres and filters ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Modal))] public partial bool PanelOpen { get; set; }
    /// <summary>Something's over the store (the panel, or a game's prices): the rest waits.</summary>
    public bool Modal => PanelOpen || DetailOpen;
    public int FilterCount => Filters.Count(f => f.IsSet);
    public string FilterButton => FilterCount > 0 ? $"Filters · {FilterCount}" : "Filters";
    /// <summary>"Steam · Under £10 · 50% off or more": the filters in use, under the heading.</summary>
    public string FilterSummary => string.Join(" · ", Filters.Where(f => f.IsSet).Select(f => f.Label));

    [RelayCommand] public void OpenPanel() { if (!DetailOpen) { RelabelFilters(); PanelOpen = true; } }
    [RelayCommand] public void ClosePanel() => PanelOpen = false;

    /// <summary>A choice in the panel: that filter set to it, straight away.</summary>
    [RelayCommand]
    private void Choose(StoreChoiceItem? item)
    {
        if (item is null || item.Filter.Index == item.Index) return;
        item.Filter.Index = item.Index;
        RelabelFilters();
        _ = ReloadAsync();
    }

    /// <summary>A genre in the panel: its deals (the panel closes).</summary>
    [RelayCommand]
    private void PickGenre(StoreCategoryItem? genre)
    {
        PanelOpen = false;
        SelectCategory(genre);
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFeatured), nameof(IsGrid), nameof(IsWishlist), nameof(IsGenre), nameof(GenreButton))] public partial StoreCategory Category { get; set; } = StoreCatalog.Categories[0];
    /// <summary>Featured: rows of categories. Otherwise (a category, or a search): a grid.</summary>
    public bool IsFeatured => Category.Key == StoreCatalog.FeaturedKey && !Searching;
    public bool IsGrid => !IsFeatured;
    public ObservableCollection<StoreRowViewModel> Rows { get; } = [];
    public ObservableCollection<StoreGameViewModel> Games { get; } = [];

    public StoreFilterItem ShopFilter { get; } = new("Store", "Icon.Shop", [new StoreChoice("Every store", new DealsFilter())]);
    public StoreFilterItem PriceFilter { get; } = new("Price", "Icon.Cash", StoreCatalog.Prices);
    public StoreFilterItem DiscountFilter { get; } = new("Discount", "Icon.Percent", StoreCatalog.Discounts);
    public StoreFilterItem RatingFilter { get; } = new("Rating", "Icon.Star", StoreCatalog.Ratings);
    public StoreFilterItem SortFilter { get; } = new("Sort", "Icon.Sort", StoreCatalog.Sorts);
    public IReadOnlyList<StoreFilterItem> Filters { get; }
    public bool HasFilters => Filters.Any(f => f.IsSet);

    [ObservableProperty] public partial bool Loading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }
    public bool HasError => Error is not null;
    [ObservableProperty] public partial bool NeedsKey { get; set; }
    [ObservableProperty] public partial bool HasMore { get; set; }
    [ObservableProperty] public partial string Heading { get; set; } = "Featured";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Searching), nameof(IsFeatured), nameof(IsWishlist), nameof(IsGrid))] public partial string Search { get; set; } = "";
    public bool Searching => Search.Trim().Length >= 2;

    public string PlatformNote => StoreRules.Current switch
    {
        StorePlatform.Mac => "Games that run on a Mac, cheapest first.",
        StorePlatform.Linux => "Linux games, and Windows games from Steam, Epic and GOG (they play through Proton or Heroic).",
        _ => "Every PC store, cheapest first.",
    };

    private string? _country;
    private string Country => _country ??= StoreCountry.Detect(_settings.Current.Locale);

    /// <summary>The page or tab came into view: load the first time (and again with a new key).</summary>
    public void Opened()
    {
        if (_opened && _keyUsed == MarketKey.Resolve(_settings.Current.StoreApiKey)) return;
        _opened = true;
        _ = ReloadAsync();
    }

    partial void OnSearchChanged(string value)
    {
        _searchDebounce?.Stop();
        _searchDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(450), DispatcherPriority.Background, (t, e) =>
        {
            ((DispatcherTimer)t!).Stop();
            _ = ReloadAsync();
        });
        _searchDebounce.Start();
    }

    [RelayCommand]
    private void SelectCategory(StoreCategoryItem? item)
    {
        if (item is null) return;
        Search = "";
        _searchDebounce?.Stop();
        Category = item.Category;
        foreach (var c in Categories) c.IsOn = c == item;
        _ = ReloadAsync();
    }

    /// <summary>LB / RB in couch mode: the category before or after.</summary>
    public void NextCategory(int delta)
    {
        int at = Categories.ToList().FindIndex(c => c.Category == Category);
        SelectCategory(Categories[((at + delta) % Categories.Count + Categories.Count) % Categories.Count]);
    }

    /// <summary>A Featured row's "See all": its category.</summary>
    [RelayCommand]
    private void SeeAll(StoreRowViewModel? row)
    {
        if (row is not null) SelectCategory(Categories.FirstOrDefault(c => c.Category == row.Category));
    }

    /// <summary>A filter pressed: its next choice (round to the first after the last).</summary>
    [RelayCommand]
    private void CycleFilter(StoreFilterItem? f)
    {
        if (f is null) return;
        f.Index = (f.Index + 1) % f.Choices.Count;
        RelabelFilters();
        _ = ReloadAsync();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        foreach (var f in Filters) f.Index = 0;
        RelabelFilters();
        _ = ReloadAsync();
    }

    [RelayCommand] private void ClearSearch() => Search = "";
    [RelayCommand] private Task Retry() => ReloadAsync();

    private void RelabelFilters()
    {
        foreach (var f in Filters) { f.Label = f.Choice.Label(_currency); f.SyncOptions(_currency); }
        foreach (var c in Categories) c.Label = c.Category.Label(_currency);
        foreach (var r in Rows) r.Title = r.Category.Label(_currency);
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(FilterCount));
        OnPropertyChanged(nameof(FilterButton));
        OnPropertyChanged(nameof(FilterSummary));
    }

    /// <summary>The filters together (and the platform, on a Mac).</summary>
    private DealsFilter UserFilter =>
        Filters.Aggregate(StoreCatalog.ForPlatform(StoreRules.Current), (acc, f) => acc.And(f.Choice.Filter));

    private IReadOnlyList<int> ShopsToAsk => ShopFilter.Choice.Shop is { } one ? [one] : _shopIds ?? [];

    private Itad? Client()
    {
        var key = MarketKey.Resolve(_settings.Current.StoreApiKey);
        if (key is null) { _itad = null; _keyUsed = null; return null; }
        if (_itad is null || _keyUsed != key)
        {
            _itad = new Itad(key, Path.Combine(XStream.Core.Config.AppPaths.Root, "store-cache"));
            _keyUsed = key;
            _allShops = null;
            _shopIds = null;
        }
        return _itad;
    }

    private async Task EnsureShopsAsync(Itad itad, CancellationToken ct)
    {
        if (_allShops is not null) return;
        _allShops = await itad.ShopsAsync(Country, ct);
        _shopIds = _allShops.Where(s => StoreRules.ShopFits(s.Title, StoreRules.Current)).Select(s => s.Id).ToList();
        ShopFilter.Choices = StoreCatalog.Shops(_allShops, StoreRules.Current);
        ShopFilter.Index = 0;
    }

    private void SeeCurrency(string? currency)
    {
        if (currency is null || currency == _currency) return;
        _currency = currency;
        RelabelFilters();
    }

    /// <summary>XSTREAM_DEMO_STORE=1 (testing): sample prices with no network; "detail" opens the first game's details too.</summary>
    private static string? Demo => Environment.GetEnvironmentVariable("XSTREAM_DEMO_STORE");

    private static ItadDeal SampleDeal(string shop, decimal price, decimal regular, string[] platforms, string? drm = null) =>
        new(new ItadNamed(0, shop), new ItadMoney(price, "GBP"), new ItadMoney(regular, "GBP"), regular > price ? (int)Math.Round((1 - price / regular) * 100) : 0,
            null, drm is null ? [] : [new ItadNamed(0, drm)], platforms.Select((x, i) => new ItadNamed(i, x)).ToList(), DateTimeOffset.Now.AddDays(5), "https://isthereanydeal.com/");

    private static readonly (string Title, decimal Price, decimal Regular, string Shop)[] Samples =
    [
        ("Starfall Odyssey", 9.99m, 39.99m, "Steam"), ("Neon Drift", 4.49m, 14.99m, "GOG"), ("Hollow Crown", 17.99m, 29.99m, "Fanatical"),
        ("Tidebreaker", 0m, 0m, "Epic Game Store"), ("Ironvale Tactics", 12.74m, 24.99m, "Humble Store"), ("Quiet Harbour", 6.79m, 16.99m, "Microsoft Store"),
        ("Skyline Racers", 19.99m, 49.99m, "Green Man Gaming"), ("Mosslight", 3.24m, 12.99m, "Steam"), ("Ember Vale", 7.49m, 24.99m, "Steam"),
    ];

    private IEnumerable<StoreGameViewModel> SampleGames(int seed) => Samples.Skip(seed % 3).Concat(Samples.Take(seed % 3))
        .Select((x, i) => new StoreGameViewModel($"demo-{seed}-{i}", x.Title, DemoArt(x.Title)) { Best = SampleDeal(x.Shop, x.Price, x.Regular, ["Windows", "Linux"]) });

    /// <summary>XSTREAM_DEMO_STORE_ART=folder (testing): covers from files named after the sample games.</summary>
    private static string? DemoArt(string title) =>
        Environment.GetEnvironmentVariable("XSTREAM_DEMO_STORE_ART") is { } dir && File.Exists(Path.Combine(dir, title + ".png")) ? "file://" + Path.Combine(dir, title + ".png") : null;

    private bool _demoPanel;

    private void ShowDemo()
    {
        NeedsKey = false;
        SeeCurrency("GBP");
        if (ShopFilter.Choices.Count == 1)
            ShopFilter.Choices = StoreCatalog.Shops(Samples.Select((x, i) => new ItadShop(i + 1, x.Shop, 100 - i)).DistinctBy(x => x.Title), StoreRules.Current);
        if (Demo == "panel" && !_demoPanel) { _demoPanel = true; PriceFilter.Index = 2; DiscountFilter.Index = 2; PanelOpen = true; }
        RelabelFilters();
        Heading = Searching ? $"Results for “{Search.Trim()}”" : Category.Label(_currency);
        Rows.Clear();
        Games.Clear();
        if (IsFeatured)
        {
            int n = 0;
            foreach (var c in StoreCatalog.Categories.Where(c => c.Featured))
            {
                var row = new StoreRowViewModel(c, c.Label(_currency)) { Loading = false };
                foreach (var g in SampleGames(n++)) { row.Games.Add(g); _ = LoadPosterAsync(g); }
                Rows.Add(row);
            }
        }
        else Show(IsWishlist ? SampleGames(2).Take(4) : SampleGames(1), replace: true);
        HasMore = IsGrid && !Searching;
        if (Demo == "detail" && (Rows.FirstOrDefault()?.Games.FirstOrDefault() ?? Games.FirstOrDefault()) is { } first)
        {
            Selected = first;
            var offers = StoreRules.Offers(
            [
                SampleDeal("Steam", 9.99m, 39.99m, ["Windows", "Linux"]), SampleDeal("Fanatical", 8.79m, 39.99m, ["Windows"], "Steam"),
                SampleDeal("Microsoft Store", 13.99m, 34.99m, ["Windows"]), SampleDeal("GOG", 11.99m, 39.99m, ["Windows", "Mac", "Linux"]),
                SampleDeal("Epic Game Store", 39.99m, 39.99m, ["Windows"]),
            ], StoreRules.Current);
            Offers.Clear();
            for (int i = 0; i < offers.Count; i++) Offers.Add(new StoreOfferViewModel(offers[i], i == 0));
            DetailFacts = "2025 · Lantern Works · 92% positive on Steam · Action, RPG, Open World";
            HistoryLowText = "Lowest ever: " + Money.Format(7.99m, "GBP");
            BoughtAt = Offers[0];
            InstallLink = "steam://install/1";
            Wishlist.Add(first.Id, first.Title, null, null, DateTimeOffset.UtcNow);
            SyncWish();
        }
    }

    private async Task ReloadAsync()
    {
        if (Demo is not null) { ShowDemo(); return; }
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        var ct = cts.Token;
        Error = null;
        var itad = Client();
        NeedsKey = itad is null;
        if (itad is null) { Games.Clear(); Rows.Clear(); HasMore = false; return; }
        Loading = true;
        try
        {
            await EnsureShopsAsync(itad, ct);
            RelabelFilters();
            if (Searching) await SearchAsync(itad, ct);
            else if (IsFeatured) await FeaturedAsync(itad, ct);
            else if (IsWishlist) await WishlistAsync(itad, ct);
            else
            {
                Heading = Category.Label(_currency);
                Rows.Clear();
                _nextOffset = 0;
                await LoadPageAsync(itad, replace: true, ct);
                if (Games.Count == 0 && !ct.IsCancellationRequested) Error = HasFilters ? "Nothing matches these filters." : "No deals here right now.";
            }
        }
        catch (MarketException e) { if (!ct.IsCancellationRequested) Error = e.Message; }
        catch (OperationCanceledException) { }
        finally { if (_loadCts == cts) Loading = false; }
    }

    /// <summary>Featured: a row per featured category, filled side by side (each answer is kept for half an hour).</summary>
    private async Task FeaturedAsync(Itad itad, CancellationToken ct)
    {
        Heading = "Featured";
        Games.Clear();
        HasMore = false;
        Rows.Clear();
        var user = UserFilter;
        var rows = StoreCatalog.Categories.Where(c => c.Featured).Select(c => new StoreRowViewModel(c, c.Label(_currency))).ToList();
        foreach (var r in rows) Rows.Add(r);
        string? problem = null;
        await Task.WhenAll(rows.Select(async row =>
        {
            try
            {
                string sort = SortFilter.IsSet ? SortFilter.Choice.Sort! : row.Category.Sort;
                var page = await itad.DealsAsync(Country, ShopsToAsk, row.Category.Filter.And(user), 0, RowSize, sort, ct);
                if (ct.IsCancellationRequested) return;
                var games = Usable(page.List).ToList();
                SeeCurrency(games.FirstOrDefault()?.Best?.Price.Currency);
                Fill(row.Games, games);
                row.Empty = row.Games.Count == 0;
            }
            catch (MarketException e) { row.Empty = true; problem = e.Message; }
            finally { row.Loading = false; }
        }));
        if (ct.IsCancellationRequested) return;
        // Rows with nothing in them (a strict filter) step aside.
        foreach (var r in Rows.Where(r => r.Empty).ToList()) Rows.Remove(r);
        if (Rows.Count == 0) Error = problem ?? (HasFilters ? "Nothing matches these filters." : "Couldn't load the store right now.");
    }

    private async Task SearchAsync(Itad itad, CancellationToken ct)
    {
        string q = Search.Trim();
        Heading = $"Results for “{q}”";
        Rows.Clear();
        var found = (await itad.SearchAsync(q, 40, ct)).Where(g => g.Type is null or "game" && !g.Mature).Take(30).ToList();
        if (ct.IsCancellationRequested) return;
        var prices = found.Count == 0 ? [] : await itad.PricesAsync(found.Select(g => g.Id).ToList(), Country, ShopsToAsk, ct);
        if (ct.IsCancellationRequested) return;
        var byId = prices.ToDictionary(p => p.Id);
        var user = UserFilter;
        int? shop = ShopFilter.Choice.Shop;
        var games = new List<StoreGameViewModel>();
        foreach (var g in found)
        {
            var vm = new StoreGameViewModel(g.Id, g.Title, g.Assets?.Boxart ?? g.Assets?.Banner400);
            var offers = byId.TryGetValue(g.Id, out var p) ? StoreRules.Offers(p.Deals, StoreRules.Current) : [];
            vm.Best = offers.FirstOrDefault(d => StoreCatalog.Allows(d, user, shop));
            // A filter set: only games it allows. None set: every match, priced or not.
            if (vm.Best is null && HasFilters) continue;
            games.Add(vm);
        }
        if (SortFilter.Choice.Sort == "price") games = [.. games.OrderBy(g => g.Best?.Price.Amount ?? decimal.MaxValue)];
        SeeCurrency(games.FirstOrDefault(g => g.Best is not null)?.Best?.Price.Currency);
        Show(games, replace: true);
        HasMore = false;
        if (Games.Count == 0) Error = HasFilters ? $"Nothing for “{q}” matches these filters." : $"Nothing found for “{q}”.";
    }

    [RelayCommand]
    private async Task MoreAsync()
    {
        if (Client() is not { } itad || Loading || Searching || IsFeatured || IsWishlist) return;
        Loading = true;
        try { await LoadPageAsync(itad, replace: false, default); }
        catch (MarketException e) { Error = e.Message; }
        finally { Loading = false; }
    }

    private async Task LoadPageAsync(Itad itad, bool replace, CancellationToken ct)
    {
        string sort = SortFilter.IsSet ? SortFilter.Choice.Sort! : Category.Sort;
        var page = await itad.DealsAsync(Country, ShopsToAsk, Category.Filter.And(UserFilter), _nextOffset, PageSize, sort, ct);
        if (ct.IsCancellationRequested) return;
        _nextOffset = page.NextOffset;
        HasMore = page.HasMore;
        var games = Usable(page.List).ToList();
        SeeCurrency(games.FirstOrDefault()?.Best?.Price.Currency);
        Show(games, replace);
    }

    /// <summary>The deals worth showing here: games, not mature, sold for this computer.</summary>
    private static IEnumerable<StoreGameViewModel> Usable(IEnumerable<ItadListedDeal> list) =>
        list.Where(d => d.Type is null or "game" && !d.Mature && StoreRules.DealFits(d.Deal, StoreRules.Current))
            .Select(d => new StoreGameViewModel(d.Id, d.Title, d.Assets?.Boxart ?? d.Assets?.Banner400) { Best = d.Deal });

    private void Show(IEnumerable<StoreGameViewModel> games, bool replace)
    {
        if (replace) Games.Clear();
        Fill(Games, games);
    }

    private void Fill(ObservableCollection<StoreGameViewModel> into, IEnumerable<StoreGameViewModel> games)
    {
        var installed = _installed();
        foreach (var g in games)
        {
            if (into.Any(x => x.Id == g.Id)) continue;
            g.Installed = StoreRules.FindInstalled(g.Title, null, installed) is not null;
            into.Add(g);
            _ = LoadPosterAsync(g);
        }
    }

    // ---- Covers, kept on disk ----

    private async Task LoadPosterAsync(StoreGameViewModel g)
    {
        if (g.ArtUrl is null) return;
        try
        {
            Directory.CreateDirectory(_artDir);
            string file = Path.Combine(_artDir, g.Id + ".jpg");
            if (g.ArtUrl.StartsWith("file://", StringComparison.Ordinal)) file = g.ArtUrl["file://".Length..];
            else if (!File.Exists(file))
            {
                var bytes = await Http.GetByteArrayAsync(g.ArtUrl);
                await File.WriteAllBytesAsync(file + ".tmp", bytes);
                File.Move(file + ".tmp", file, true);
            }
            g.Poster = await Task.Run(() => { using var f = File.OpenRead(file); return Bitmap.DecodeToWidth(f, 300); });
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or ArgumentException or InvalidOperationException) { }
    }

    // ---- A game's details: every shop's price ----

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailOpen), nameof(Modal), nameof(OnWishlist), nameof(WishText), nameof(AlertText))] public partial StoreGameViewModel? Selected { get; set; }
    public bool DetailOpen => Selected is not null;
    public ObservableCollection<StoreOfferViewModel> Offers { get; } = [];
    [ObservableProperty] public partial bool DetailLoading { get; set; }
    [ObservableProperty] public partial string DetailFacts { get; set; } = "";
    [ObservableProperty] public partial string HistoryLowText { get; set; } = "";
    [ObservableProperty] public partial string? DetailError { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBought))] public partial StoreOfferViewModel? BoughtAt { get; set; }
    public bool HasBought => BoughtAt is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanInstall), nameof(InstallText))] public partial string? InstallLink { get; set; }
    public bool CanInstall => InstallLink is not null && InstalledGame is null;
    public string InstallText => BoughtAt is { } b && StoreRules.Launcher(b.Deal) is { } l
        ? l == "Steam" && InstallLink?.StartsWith("steam://install", StringComparison.Ordinal) == true ? "Install with Steam" : $"Open {l} to install"
        : "Install";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsInstalled), nameof(CanInstall))] public partial InstalledGame? InstalledGame { get; set; }
    public bool IsInstalled => InstalledGame is not null;
    private int? _steamAppId;

    [RelayCommand]
    private async Task Open(StoreGameViewModel? game)
    {
        if (game is null || Client() is not { } itad) return;
        Selected = game;
        Offers.Clear();
        DetailFacts = "";
        HistoryLowText = "";
        DetailError = null;
        BoughtAt = null;
        InstallLink = null;
        _steamAppId = null;
        InstalledGame = StoreRules.FindInstalled(game.Title, null, _installed());
        DetailLoading = true;
        try
        {
            await EnsureShopsAsync(itad, default);
            var pricesTask = itad.PricesAsync([game.Id], Country, _shopIds ?? []);
            var infoTask = itad.InfoAsync(game.Id);
            var prices = (await pricesTask).FirstOrDefault();
            if (Selected != game) return;
            var offers = prices is null ? [] : StoreRules.Offers(prices.Deals, StoreRules.Current);
            for (int i = 0; i < offers.Count; i++) Offers.Add(new StoreOfferViewModel(offers[i], i == 0));
            game.Best = offers.FirstOrDefault() ?? game.Best;
            if (prices?.HistoryLow?.All is { } low) HistoryLowText = $"Lowest ever: {Money.Format(low)}";
            if (offers.Count == 0) DetailError = "No store sells this for this computer right now.";
            try
            {
                var info = await infoTask;
                if (Selected != game) return;
                _steamAppId = info.SteamAppId;
                InstalledGame = StoreRules.FindInstalled(game.Title, info.SteamAppId, _installed());
                var facts = new List<string>();
                if (info.ReleaseDate is { Length: >= 4 } rd) facts.Add(rd[..4]);
                if (info.Developers is { Count: > 0 } dev) facts.Add(dev[0].Name);
                if (info.Reviews?.FirstOrDefault(r => r.Source == "Steam" && r.Score is not null) is { } rev) facts.Add($"{rev.Score}% positive on Steam");
                if (info.Tags is { Count: > 0 } tags) facts.Add(string.Join(", ", tags.Take(3)));
                DetailFacts = string.Join(" · ", facts);
            }
            catch (MarketException) { } // the prices are what matter
        }
        catch (MarketException e) { if (Selected == game) DetailError = e.Message; }
        finally { if (Selected == game) DetailLoading = false; }
    }

    [RelayCommand] public void CloseDetail() => Selected = null;

    /// <summary>B: closes a game's details first.</summary>
    public bool Back()
    {
        if (PanelOpen) { PanelOpen = false; return true; }
        if (!DetailOpen) return false;
        CloseDetail();
        return true;
    }

    /// <summary>Buy: the shop's page (IsThereAnyDeal's link, as given), in the browser or the store's app.</summary>
    [RelayCommand]
    private async Task Buy(StoreOfferViewModel? offer)
    {
        if (offer is null) return;
        var game = Selected;
        string link = offer.Deal.Url;
        // In the store's own app, when it's here (see StoreApp); the browser otherwise.
        if (_settings.Current.BuyInStoreApp && Demo is null && await StoreApp.ResolveAsync(link) is { } page && StoreApp.Link(page, StoreApp.Has) is { } app) link = app;
        StreamLauncher.Trace($"Store: buying {game?.Title} at {offer.Shop}: {(link == offer.Deal.Url ? "browser" : link.Split(':')[0])}");
        try { InstalledGames.Start(LocalLaunch.Link(link)); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { InstalledGames.Start(LocalLaunch.Link(offer.Deal.Url)); }
        if (Selected != game) return;
        BoughtAt = offer;
        InstallLink = StoreRules.InstallLink(StoreRules.Launcher(offer.Deal), _steamAppId, StoreRules.Current);
    }

    [RelayCommand]
    private void Install()
    {
        if (InstallLink is not { } link) return;
        StreamLauncher.Trace($"Store: install {Selected?.Title} ({link})");
        InstalledGames.Start(LocalLaunch.Link(link));
    }

    [RelayCommand]
    private void Play()
    {
        if (InstalledGame is not { } g) return;
        InstalledGames.Start(g.Launch);
    }

    /// <summary>The page's credit: IsThereAnyDeal's site.</summary>
    [RelayCommand] private static void OpenCredit() => InstalledGames.Start(LocalLaunch.Link("https://isthereanydeal.com/"));

    /// <summary>A key was entered in Settings: start again with it.</summary>
    public void KeyChanged() { _opened = false; _itad = null; _allShops = null; if (NeedsKey || HasError) Opened(); }
}
