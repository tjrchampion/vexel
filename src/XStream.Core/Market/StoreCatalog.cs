namespace XStream.Core.Market;

/// <summary>A shelf of the store: its name, how its deals are chosen, and their order.</summary>
/// <param name="Key">Stable id ("deals", "lows", "tag:RPG").</param>
/// <param name="Price">For "Under N": the price limit, shown in the shop's currency.</param>
/// <param name="Icon">The app's icon resource for it ("Icon.Fire").</param>
public sealed record StoreCategory(string Key, string Name, DealsFilter Filter, string Sort = "-cut", decimal? Price = null, bool Featured = false, string Icon = "Icon.Tag")
{
    /// <summary>The name to show ("Under £10" once the currency is known).</summary>
    public string Label(string? currency) => Price is { } p ? $"Under {Money.Whole(p, currency)}" : Name;
}

/// <summary>A choice in one of the store's filters (Store, Price, Discount, Rating, Sort).</summary>
public sealed record StoreChoice(string Name, DealsFilter Filter, int? Shop = null, string? Sort = null, decimal? Price = null)
{
    public string Label(string? currency) => Price is { } p ? $"Under {Money.Whole(p, currency)}" : Name;
}

/// <summary>
/// The store's categories and filters. Most shelves only take games people liked on Steam (enough reviews, mostly
/// positive), so a "deal" isn't a 95%-off game nobody plays. Public for tests.
/// </summary>
public static class StoreCatalog
{
    /// <summary>Featured: a row of each featured category, not a list of its own.</summary>
    public const string FeaturedKey = "featured";
    /// <summary>The games you're waiting for: not a list of IsThereAnyDeal's.</summary>
    public const string WishlistKey = "wishlist";

    private static readonly DealsFilter Liked = new(SteamPercMin: 70, SteamCountMin: 500);

    public static readonly IReadOnlyList<StoreCategory> Categories =
    [
        new(FeaturedKey, "Featured", new DealsFilter(), Icon: "Icon.Sparkle"),
        new(WishlistKey, "Wishlist", new DealsFilter(), Icon: "Icon.Heart"),
        new("deals", "Best deals", Liked with { CutMin = 20 }, Featured: true, Icon: "Icon.Fire"),
        new("lows", "Lowest price ever", new DealsFilter(HistoricalLow: true, SteamCountMin: 200), Featured: true, Icon: "Icon.TrendDown"),
        new("new", "New releases", new DealsFilter(ReleaseDays: 120, CutMin: 10, SteamCountMin: 50), Featured: true, Icon: "Icon.Rocket"),
        new("top", "Top rated", new DealsFilter(SteamPercMin: 90, SteamCountMin: 2000), Featured: true, Icon: "Icon.Star"),
        new("cheap", "Under 10", Liked with { PriceMax = 10 }, Sort: "price", Price: 10, Featured: true, Icon: "Icon.Cash"),
        new("free", "Free to keep", new DealsFilter(PriceMax: 0), Featured: true, Icon: "Icon.Gift"),
        new("ending", "Ending soon", new DealsFilter(ExpiryHours: 48, SteamCountMin: 200), Featured: true, Icon: "Icon.Clock"),
        Tag("Action", "Icon.Bolt"), Tag("Adventure", "Icon.Compass"), Tag("RPG", "Icon.Sword"), Tag("Strategy", "Icon.Chess"),
        Tag("Shooter", "Icon.Target"), Tag("Racing", "Icon.Flag"), Tag("Sports", "Icon.Trophy"), Tag("Simulation", "Icon.Chip"),
        Tag("Puzzle", "Icon.Puzzle"), Tag("Horror", "Icon.Ghost"), Tag("Platformer", "Icon.Stairs"), Tag("Co-op", "Icon.Friends"),
        Tag("Indie", "Icon.Heart"),
    ];

    private static StoreCategory Tag(string tag, string icon) => new("tag:" + tag, tag, new DealsFilter(Tags: [tag], SteamCountMin: 100), Icon: icon);

    public static StoreCategory Category(string? key) => Categories.FirstOrDefault(c => c.Key == key) ?? Categories[0];

    public static readonly IReadOnlyList<StoreChoice> Prices =
    [
        new("Any price", new DealsFilter()),
        new("Under 5", new DealsFilter(PriceMax: 5), Price: 5),
        new("Under 10", new DealsFilter(PriceMax: 10), Price: 10),
        new("Under 20", new DealsFilter(PriceMax: 20), Price: 20),
        new("Under 40", new DealsFilter(PriceMax: 40), Price: 40),
    ];

    public static readonly IReadOnlyList<StoreChoice> Discounts =
    [
        new("Any discount", new DealsFilter()),
        new("25% off or more", new DealsFilter(CutMin: 25)),
        new("50% off or more", new DealsFilter(CutMin: 50)),
        new("75% off or more", new DealsFilter(CutMin: 75)),
    ];

    public static readonly IReadOnlyList<StoreChoice> Ratings =
    [
        new("Any rating", new DealsFilter()),
        new("70%+ on Steam", new DealsFilter(SteamPercMin: 70, SteamCountMin: 50)),
        new("80%+ on Steam", new DealsFilter(SteamPercMin: 80, SteamCountMin: 50)),
        new("90%+ on Steam", new DealsFilter(SteamPercMin: 90, SteamCountMin: 50)),
    ];

    public static readonly IReadOnlyList<StoreChoice> Sorts =
    [
        new("Biggest saving", new DealsFilter(), Sort: "-cut"),
        new("Lowest price", new DealsFilter(), Sort: "price"),
    ];

    /// <summary>The shops to offer as a filter: "Every store", then the big ones this computer can use, by how many deals they have.</summary>
    public static IReadOnlyList<StoreChoice> Shops(IEnumerable<ItadShop> shops, StorePlatform p)
    {
        var list = new List<StoreChoice> { new("Every store", new DealsFilter()) };
        list.AddRange(shops.Where(s => StoreRules.ShopFits(s.Title, p) && s.Deals > 0).OrderByDescending(s => s.Deals).Take(14)
            .Select(s => new StoreChoice(s.Title, new DealsFilter(), Shop: s.Id)));
        return list;
    }

    /// <summary>Platform filter for the request: a Mac asks for Mac games; elsewhere the rules sort it out afterwards.</summary>
    public static DealsFilter ForPlatform(StorePlatform p) => p == StorePlatform.Mac ? new DealsFilter(Platforms: [2]) : new DealsFilter();

    /// <summary>
    /// Search results don't come through the deals filters: the same choices applied to a game's cheapest price here.
    /// Ratings aren't in prices, so they don't narrow a search.
    /// </summary>
    public static bool Allows(ItadDeal d, DealsFilter f, int? shop) =>
        (shop is null || d.Shop.Id == shop) && (f.PriceMax is not { } max || d.Price.Amount <= max) && (f.CutMin is not { } cut || d.Cut >= cut);
}
