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
/// The Store page: prices for PC games across the stores (Steam, the Microsoft Store, Epic, GOG, Humble, Fanatical,
/// Green Man Gaming, Ubisoft, EA and more, from IsThereAnyDeal), cheapest first, for the stores whose games run on this
/// computer. Today's best deals, or search. Buying happens at the store (IsThereAnyDeal's link to it, as given); after
/// that, Steam installs the game straight from here and the other stores' apps open on their library. Installed games
/// show up on Home by themselves.
/// </summary>
public sealed partial class StoreViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly Func<IReadOnlyList<InstalledGame>> _installed;
    private readonly string _artDir = Path.Combine(XStream.Core.Config.AppPaths.Art, "store");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private Itad? _itad;
    private string? _keyUsed;
    private IReadOnlyList<int>? _shops;
    private int _nextOffset;
    private CancellationTokenSource? _searchCts;
    private DispatcherTimer? _searchDebounce;
    private bool _opened;

    public StoreViewModel(SettingsStore settings, Func<IReadOnlyList<InstalledGame>> installed)
    {
        _settings = settings;
        _installed = installed;
    }

    public ObservableCollection<StoreGameViewModel> Games { get; } = [];
    [ObservableProperty] public partial bool Loading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }
    public bool HasError => Error is not null;
    [ObservableProperty] public partial bool NeedsKey { get; set; }
    [ObservableProperty] public partial bool HasMore { get; set; }
    [ObservableProperty] public partial string Heading { get; set; } = "Best deals today";
    [ObservableProperty] public partial string Search { get; set; } = "";
    /// <summary>"-cut" (biggest saving) or "price" (lowest price).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SortBySaving), nameof(SortByPrice))] public partial string Sort { get; set; } = "-cut";
    public bool SortBySaving => Sort == "-cut";
    public bool SortByPrice => Sort == "price";
    public bool Searching => Search.Trim().Length >= 2;

    public string PlatformNote => StoreRules.Current switch
    {
        StorePlatform.Mac => "Showing games that run on a Mac.",
        StorePlatform.Linux => "Showing Linux games, and Windows games from Steam, Epic and GOG (they play through Proton or Heroic).",
        _ => "Every PC store, cheapest first.",
    };

    private string? _country;
    private string Country => _country ??= StoreCountry.Detect(_settings.Current.Locale);

    /// <summary>The page came into view: load today's deals the first time.</summary>
    public void Opened()
    {
        if (_opened && _keyUsed == MarketKey.Resolve(_settings.Current.StoreApiKey)) return;
        _opened = true;
        _ = ReloadAsync();
    }

    partial void OnSearchChanged(string value)
    {
        OnPropertyChanged(nameof(Searching));
        _searchDebounce?.Stop();
        _searchDebounce = new DispatcherTimer(TimeSpan.FromMilliseconds(450), DispatcherPriority.Background, (t, e) =>
        {
            ((DispatcherTimer)t!).Stop();
            _ = ReloadAsync();
        });
        _searchDebounce.Start();
    }

    [RelayCommand]
    private Task SetSort(string? sort)
    {
        if (sort is null || sort == Sort) return Task.CompletedTask;
        Sort = sort;
        return ReloadAsync();
    }

    [RelayCommand] private void ClearSearch() => Search = "";
    [RelayCommand] private Task Retry() => ReloadAsync();

    private Itad? Client()
    {
        var key = MarketKey.Resolve(_settings.Current.StoreApiKey);
        if (key is null) { _itad = null; _keyUsed = null; return null; }
        if (_itad is null || _keyUsed != key) { _itad = new Itad(key, Path.Combine(XStream.Core.Config.AppPaths.Root, "store-cache")); _keyUsed = key; _shops = null; }
        return _itad;
    }

    private async Task<IReadOnlyList<int>> ShopsAsync(Itad itad, CancellationToken ct)
    {
        if (_shops is not null) return _shops;
        var all = await itad.ShopsAsync(Country, ct);
        return _shops = all.Where(s => StoreRules.ShopFits(s.Title, StoreRules.Current)).Select(s => s.Id).ToList();
    }

    /// <summary>XSTREAM_DEMO_STORE=1 (testing): sample prices with no network; "detail" opens the first game's details too.</summary>
    private static string? Demo => Environment.GetEnvironmentVariable("XSTREAM_DEMO_STORE");

    private static ItadDeal SampleDeal(string shop, decimal price, decimal regular, string[] platforms, string? drm = null) =>
        new(new ItadNamed(0, shop), new ItadMoney(price, "GBP"), new ItadMoney(regular, "GBP"), regular > price ? (int)Math.Round((1 - price / regular) * 100) : 0,
            null, drm is null ? [] : [new ItadNamed(0, drm)], platforms.Select((x, i) => new ItadNamed(i, x)).ToList(), DateTimeOffset.Now.AddDays(5), "https://isthereanydeal.com/");

    private void ShowDemo()
    {
        NeedsKey = false;
        Heading = "Best deals today";
        var samples = new (string Title, decimal Price, decimal Regular, string Shop)[]
        {
            ("Starfall Odyssey", 9.99m, 39.99m, "Steam"), ("Neon Drift", 4.49m, 14.99m, "GOG"), ("Hollow Crown", 17.99m, 29.99m, "Fanatical"),
            ("Tidebreaker", 0m, 0m, "Epic Game Store"), ("Ironvale Tactics", 12.74m, 24.99m, "Humble Store"), ("Quiet Harbour", 6.79m, 16.99m, "Microsoft Store"),
            ("Skyline Racers", 19.99m, 49.99m, "Green Man Gaming"), ("Mosslight", 3.24m, 12.99m, "Steam"),
        };
        Show(samples.Where(x => StoreRules.ShopFits(x.Shop, StoreRules.Current))
            .Select((x, i) => new StoreGameViewModel("demo-" + i, x.Title, null) { Best = SampleDeal(x.Shop, x.Price, x.Regular, ["Windows", "Linux"]) }), replace: true);
        HasMore = true;
        if (Demo == "detail" && Games.FirstOrDefault() is { } first)
        {
            Selected = first;
            var offers = StoreRules.Offers(
            [
                SampleDeal("Steam", 9.99m, 39.99m, ["Windows", "Linux"]), SampleDeal("Fanatical", 8.79m, 39.99m, ["Windows"], "Steam"),
                SampleDeal("Microsoft Store", 13.99m, 34.99m, ["Windows"]), SampleDeal("GOG", 11.99m, 39.99m, ["Windows", "Mac", "Linux"]),
                SampleDeal("Epic Game Store", 39.99m, 39.99m, ["Windows"]),
            ], StoreRules.Current);
            for (int i = 0; i < offers.Count; i++) Offers.Add(new StoreOfferViewModel(offers[i], i == 0));
            DetailFacts = "2025 · Lantern Works · 92% positive on Steam · Action, RPG, Open World";
            HistoryLowText = "Lowest ever: " + Money.Format(7.99m, "GBP");
            BoughtAt = Offers[0];
            InstallLink = "steam://install/1";
        }
    }

    private async Task ReloadAsync()
    {
        if (Demo is not null) { ShowDemo(); return; }
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        var ct = cts.Token;
        Error = null;
        var itad = Client();
        NeedsKey = itad is null;
        if (itad is null) { Games.Clear(); HasMore = false; return; }
        Loading = true;
        try
        {
            var shops = await ShopsAsync(itad, ct);
            string q = Search.Trim();
            if (q.Length >= 2)
            {
                Heading = $"Results for “{q}”";
                var found = (await itad.SearchAsync(q, 30, ct)).Where(g => g.Type is null or "game" && !g.Mature).Take(24).ToList();
                if (ct.IsCancellationRequested) return;
                var prices = found.Count == 0 ? [] : await itad.PricesAsync(found.Select(g => g.Id).ToList(), Country, shops, ct);
                if (ct.IsCancellationRequested) return;
                var byId = prices.ToDictionary(p => p.Id);
                Show(found.Select(g =>
                {
                    var vm = new StoreGameViewModel(g.Id, g.Title, g.Assets?.Boxart ?? g.Assets?.Banner400);
                    if (byId.TryGetValue(g.Id, out var p)) vm.Best = StoreRules.Offers(p.Deals, StoreRules.Current).FirstOrDefault();
                    return vm;
                }), replace: true);
                HasMore = false;
                if (Games.Count == 0) Error = $"Nothing found for “{q}”.";
            }
            else
            {
                Heading = Sort == "price" ? "Cheapest deals today" : "Best deals today";
                _nextOffset = 0;
                await LoadDealsAsync(itad, shops, replace: true, ct);
            }
        }
        catch (MarketException e) { if (!ct.IsCancellationRequested) Error = e.Message; }
        catch (OperationCanceledException) { }
        finally { if (_searchCts == cts) Loading = false; }
    }

    [RelayCommand]
    private async Task MoreAsync()
    {
        if (Client() is not { } itad || Loading || Searching) return;
        Loading = true;
        try { await LoadDealsAsync(itad, await ShopsAsync(itad, default), replace: false, default); }
        catch (MarketException e) { Error = e.Message; }
        finally { Loading = false; }
    }

    private async Task LoadDealsAsync(Itad itad, IReadOnlyList<int> shops, bool replace, CancellationToken ct)
    {
        var page = await itad.DealsAsync(Country, shops, _nextOffset, 60, Sort, ct);
        if (ct.IsCancellationRequested) return;
        _nextOffset = page.NextOffset;
        HasMore = page.HasMore;
        Show(page.List.Where(d => d.Type is null or "game" && !d.Mature && StoreRules.DealFits(d.Deal, StoreRules.Current))
            .Select(d => new StoreGameViewModel(d.Id, d.Title, d.Assets?.Boxart ?? d.Assets?.Banner400) { Best = d.Deal }), replace);
    }

    private void Show(IEnumerable<StoreGameViewModel> games, bool replace)
    {
        if (replace) Games.Clear();
        var installed = _installed();
        foreach (var g in games)
        {
            if (Games.Any(x => x.Id == g.Id)) continue;
            g.Installed = StoreRules.FindInstalled(g.Title, null, installed) is not null;
            Games.Add(g);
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
            if (!File.Exists(file))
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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DetailOpen))] public partial StoreGameViewModel? Selected { get; set; }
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
            var shops = await ShopsAsync(itad, default);
            var pricesTask = itad.PricesAsync([game.Id], Country, shops);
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
        if (!DetailOpen) return false;
        CloseDetail();
        return true;
    }

    /// <summary>Buy: the shop's page (IsThereAnyDeal's link, as given), in the browser or the store's app.</summary>
    [RelayCommand]
    private void Buy(StoreOfferViewModel? offer)
    {
        if (offer is null) return;
        StreamLauncher.Trace($"Store: buying {Selected?.Title} at {offer.Shop}");
        InstalledGames.Start(LocalLaunch.Link(offer.Deal.Url));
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
    public void KeyChanged() { _opened = false; _itad = null; _shops = null; if (NeedsKey || HasError) Opened(); }
}
