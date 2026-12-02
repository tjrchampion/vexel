using System.Net;
using System.Text;
using XStream.Core.Local;
using XStream.Core.Market;

/// <summary>
/// The Store page: IsThereAnyDeal's answers read and cached, which prices each computer shows and in what order, what
/// buying leads to, prices written for people, and the games found from Ubisoft Connect, the EA app and Battle.net.
/// </summary>
static class MarketTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static ItadDeal Deal(string shop, decimal price, int cut = 0, string[]? platforms = null, string[]? drm = null) =>
        new(new ItadNamed(1, shop), new ItadMoney(price, "GBP"), new ItadMoney(cut > 0 ? price * 2 : price, "GBP"), cut, null,
            drm?.Select((d, i) => new ItadNamed(i, d)).ToList(), platforms?.Select((p, i) => new ItadNamed(i, p)).ToList(), null, "https://itad.link/x/");

    /// <summary>Answers like IsThereAnyDeal's API, counting the requests and checking the key.</summary>
    private sealed class FakeApi(Func<HttpRequestMessage, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public int Requests;
        public string? LastKey;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Content is { } c && c.Headers.ContentType?.ToString() != "application/json") throw new Exception("the deals list only reads plain application/json");
            LastKey = request.Headers.TryGetValues("ITAD-API-Key", out var v) ? v.Single() : null;
            var (code, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    // The API's own example (docs.isthereanydeal.com, /games/prices/v3).
    private const string PricesJson = """
        [{"id":"018d937f-012f-73b8-ab2c-898516969e6a",
          "historyLow":{"all":{"amount":0.99,"amountInt":99,"currency":"USD"},"y1":{"amount":0.99,"amountInt":99,"currency":"USD"}},
          "deals":[{"shop":{"id":61,"name":"Steam"},"price":{"amount":9.99,"amountInt":999,"currency":"USD"},
                    "regular":{"amount":9.99,"amountInt":999,"currency":"USD"},"cut":0,"voucher":null,
                    "storeLow":{"amount":0.99,"amountInt":99,"currency":"USD"},"flag":null,"drm":[],
                    "platforms":[{"id":1,"name":"Windows"},{"id":2,"name":"Mac"},{"id":3,"name":"Linux"}],
                    "timestamp":"2024-02-11T01:47:46+01:00","expiry":null,"url":"https://next.isthereanydeal.com/link/018d9386/"}]}]
        """;

    public static IEnumerable<(string, Action)> All =>
    [
        ("Store: IsThereAnyDeal's prices are read, the key goes in its header, and answers are kept on disk", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "vexel-store-" + Guid.NewGuid().ToString("N"));
            try
            {
                var api = new FakeApi(_ => (HttpStatusCode.OK, PricesJson));
                var itad = new Itad("my-key", dir, new HttpClient(api));
                var p = itad.PricesAsync(["018d937f-012f-73b8-ab2c-898516969e6a"], "GB", [61, 35]).GetAwaiter().GetResult().Single();
                Eq("my-key", api.LastKey);
                Eq(0.99m, p.HistoryLow!.All!.Amount);
                var d = p.Deals.Single();
                Eq("Steam", d.Shop.Name);
                Eq(9.99m, d.Price.Amount);
                Eq("USD", d.Price.Currency);
                Eq(3, d.Platforms!.Count);
                Eq("https://next.isthereanydeal.com/link/018d9386/", d.Url); // used as given
                // Asked again: from the disk, not the API.
                itad.PricesAsync(["018d937f-012f-73b8-ab2c-898516969e6a"], "GB", [61, 35]).GetAwaiter().GetResult();
                Eq(1, api.Requests);
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }),
        ("Game page: Steam's achievements as it keeps them on disk", () =>
        {
            var a = SteamAchievements.Parse("""[["friends",{"data":{}}],["odd"],["achievements",{"version":2,"data":{"nTotal":45,"nAchieved":2,"vecHighlight":[{"strName":"Old","strDescription":"o","bAchieved":true,"rtUnlocked":100},{"strName":"New","strDescription":"n","bAchieved":true,"rtUnlocked":200},{"strName":"Locked","bAchieved":false,"rtUnlocked":0}]}}]]""")!;
            Eq((2, 45), (a.Unlocked, a.Total));
            Eq("New,Old", string.Join(',', a.Recent.Select(r => r.Name)));
            Eq<AchievementSummary?>(null, SteamAchievements.Parse("""[["achievements",{"data":{"nTotal":0}}]]"""));
            Eq<AchievementSummary?>(null, SteamAchievements.Parse("{}"));
            Eq<AchievementSummary?>(null, SteamAchievements.Parse("not json"));
        }),
        ("Game page: play time adds up by name, not across a sleep, and is kept", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-times-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var t0 = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
                var t = new PlayTimes(file);
                t.Tick("Hades II", t0);
                t.Tick("Hades™ II", t0.AddSeconds(30));
                t.Tick("Hades II", t0.AddHours(3));            // asleep in between: not counted
                t.Tick("Hades II", t0.AddHours(3).AddSeconds(30));
                t.Tick("Other", t0.AddHours(3).AddSeconds(60)); // another game: starts from here
                t.Tick(null, t0.AddHours(3).AddSeconds(90));
                Eq(60d, Math.Round(t.For("Hades II").TotalSeconds));
                Eq(0d, t.For("Other").TotalSeconds);
                Eq(60d, Math.Round(new PlayTimes(file).For("hades ii").TotalSeconds));
            }
            finally { File.Delete(file); }
        }),
        ("Store: a busy or refusing price service gives a plain reason", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "vexel-store-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var (code, says) in new[] { ((HttpStatusCode)429, "busy"), (HttpStatusCode.Forbidden, "key"), (HttpStatusCode.InternalServerError, "500") })
                {
                    var itad = new Itad("k", dir, new HttpClient(new FakeApi(_ => (code, "{}"))));
                    try { itad.SearchAsync("halo " + code).GetAwaiter().GetResult(); throw new Exception("expected a MarketException"); }
                    catch (MarketException e) { True(e.Message.Contains(says, StringComparison.OrdinalIgnoreCase), e.Message); }
                }
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }),
        ("Store: each computer sees the prices it can use, cheapest first", () =>
        {
            var steamWin = Deal("Steam", 20, platforms: ["Windows"]);
            var gogAll = Deal("GOG", 15, 25, ["Windows", "Mac", "Linux"]);
            var ms = Deal("Microsoft Store", 10, 50, ["Windows"]);
            var fanaticalSteamKey = Deal("Fanatical", 12, 40, ["Windows"], ["Steam"]);
            var humbleWin = Deal("Humble Store", 11, 45, ["Windows"], ["DRM Free"]);
            var all = new[] { steamWin, gogAll, ms, fanaticalSteamKey, humbleWin };

            Eq("Microsoft Store,Humble Store,Fanatical,GOG,Steam", string.Join(',', StoreRules.Offers(all, StorePlatform.Windows).Select(d => d.Shop.Name)));
            Eq("GOG", string.Join(',', StoreRules.Offers(all, StorePlatform.Mac).Select(d => d.Shop.Name)));
            // Linux: Steam (and Steam keys) through Proton, GOG; not the Microsoft Store, not a Windows-only DRM-free download.
            Eq("Fanatical,GOG,Steam", string.Join(',', StoreRules.Offers(all, StorePlatform.Linux).Select(d => d.Shop.Name)));
            // A price that doesn't say what it runs on is shown.
            True(StoreRules.DealFits(Deal("2game", 5), StorePlatform.Mac), "unknown platforms");
            True(!StoreRules.ShopFits("Microsoft Store", StorePlatform.Linux) && StoreRules.ShopFits("Steam", StorePlatform.Mac), "shops");
        }),
        ("Store: after buying, Steam installs the game; other stores open their app", () =>
        {
            Eq("Steam", StoreRules.Launcher(Deal("Fanatical", 5, drm: ["Steam"])));
            Eq("Xbox app", StoreRules.Launcher(Deal("Microsoft Store", 5)));
            Eq("Epic Games", StoreRules.Launcher(Deal("Epic Game Store", 5)));
            Eq("Ubisoft Connect", StoreRules.Launcher(Deal("Ubisoft Store", 5)));
            Eq("EA app", StoreRules.Launcher(Deal("EA Store", 5)));
            Eq<string?>(null, StoreRules.Launcher(Deal("Humble Store", 5, drm: ["DRM Free"])));
            Eq("steam://install/236850", StoreRules.InstallLink("Steam", 236850, StorePlatform.Linux));
            Eq("steam://open/games", StoreRules.InstallLink("Steam", null, StorePlatform.Windows));
            Eq("com.epicgames.launcher://library", StoreRules.InstallLink("Epic Games", null, StorePlatform.Mac));
            Eq("heroic://", StoreRules.InstallLink("GOG", null, StorePlatform.Linux));
            Eq<string?>(null, StoreRules.InstallLink("Xbox app", null, StorePlatform.Windows));
            Eq("amazon-games://", StoreRules.InstallLink("Amazon Games", null, StorePlatform.Windows));
        }),
        ("Store: categories and filters combine into IsThereAnyDeal's deal filter", () =>
        {
            var f = new DealsFilter(PriceMax: 10, SteamPercMin: 70, Tags: ["RPG"]).And(new DealsFilter(PriceMax: 5, CutMin: 50, SteamPercMin: 60, Tags: ["Co-op"]));
            Eq(5m, f.PriceMax);          // the stricter price
            Eq(50, f.CutMin);
            Eq(70, f.SteamPercMin);      // the stricter rating
            Eq("RPG,Co-op", string.Join(',', f.Tags!));
            var json = System.Text.Json.JsonSerializer.Serialize(new DealsFilter(PriceMax: 0, HistoricalLow: true, ExpiryHours: 48, Platforms: [2]).ToJson());
            Eq("""{"type":[1],"price":{"min":null,"max":0},"flag":"H","expiry":48,"platform":[2]}""", json);
            // Open-ended ratings ("max": null) come back empty from the real service, so both ends are always sent.
            Eq("""{"type":[1],"cut":{"min":20,"max":100},"steamPerc":{"min":70,"max":100}}""", System.Text.Json.JsonSerializer.Serialize(new DealsFilter(CutMin: 20, SteamPercMin: 70).ToJson()));
            // Every category has a unique key, and Featured comes first.
            Eq(StoreCatalog.FeaturedKey, StoreCatalog.Categories[0].Key);
            Eq(StoreCatalog.Categories.Count, StoreCatalog.Categories.Select(c => c.Key).Distinct().Count());
            True(StoreCatalog.Categories.Count(c => c.Featured) >= 5, "featured rows");
            Eq("Under £10", StoreCatalog.Category("cheap").Label("GBP"));
            Eq("Under 10", StoreCatalog.Category("cheap").Label(null));
            Eq("Featured", StoreCatalog.Category("nope").Key == StoreCatalog.FeaturedKey ? "Featured" : "?");
            Eq("Under 20 zł", StoreCatalog.Prices[3].Label("PLN"));
        }),
        ("Store: the store filter offers the big shops this computer can use; search results obey the filters", () =>
        {
            var shops = new[] { new ItadShop(61, "Steam", 9000), new ItadShop(48, "Microsoft Store", 800), new ItadShop(35, "GOG", 3000), new ItadShop(3, "Amazon", 0) };
            Eq("Every store,Steam,GOG,Microsoft Store", string.Join(',', StoreCatalog.Shops(shops, StorePlatform.Windows).Select(c => c.Name)));
            Eq("Every store,Steam,GOG", string.Join(',', StoreCatalog.Shops(shops, StorePlatform.Linux).Select(c => c.Name)));
            Eq(61, StoreCatalog.Shops(shops, StorePlatform.Linux)[1].Shop);
            var steam10 = Deal("Steam", 10, 50) with { Shop = new ItadNamed(61, "Steam") };
            True(StoreCatalog.Allows(steam10, new DealsFilter(PriceMax: 10, CutMin: 50), 61), "allowed");
            True(!StoreCatalog.Allows(steam10, new DealsFilter(PriceMax: 9.99m), null), "too dear");
            True(!StoreCatalog.Allows(steam10, new DealsFilter(CutMin: 75), null), "not cut enough");
            True(!StoreCatalog.Allows(steam10, new DealsFilter(), 35), "another shop");
            Eq(2, StoreCatalog.ForPlatform(StorePlatform.Mac).Platforms!.Single());
            Eq<IReadOnlyList<int>?>(null, StoreCatalog.ForPlatform(StorePlatform.Windows).Platforms);
        }),
        ("Store: a game already installed is found by Steam app id, else by name", () =>
        {
            var installed = new List<InstalledGame>
            {
                new("steam:236850", "EU4", LocalStore.Steam, LocalLaunch.Link("steam://rungameid/236850")),
                new("epic:Fn", "Hades™ II", LocalStore.Epic, LocalLaunch.Link("x")),
            };
            Eq("steam:236850", StoreRules.FindInstalled("Europa Universalis IV", 236850, installed)?.Id);
            Eq("epic:Fn", StoreRules.FindInstalled("Hades II", null, installed)?.Id);
            Eq<InstalledGame?>(null, StoreRules.FindInstalled("Hades", null, installed));
        }),
        ("Store: prices are written in the shop's currency", () =>
        {
            Eq("Free", Money.Format(0, "GBP"));
            Eq("£12.49", Money.Format(12.49m, "GBP"));
            Eq("$1,299.00", Money.Format(1299m, "USD"));
            Eq("€5.00", Money.Format(5m, "EUR"));
            Eq("49.99 zł", Money.Format(49.99m, "PLN"));
            Eq("¥1,980", Money.Format(1980m, "JPY"));
            Eq("3.50 XQQ", Money.Format(3.5m, "XQQ")); // not in the list
        }),
        ("Store: the country comes from the system's locale", () =>
        {
            Eq("GB", StoreCountry.FromLocale("en_GB.UTF-8"));
            Eq("GB", StoreCountry.FromLocale("en-GB"));
            Eq("DE", StoreCountry.FromLocale("de_DE@euro"));
            Eq("CN", StoreCountry.FromLocale("zh-Hans-CN"));
            Eq("BR", StoreCountry.FromLocale("pt_BR"));
            Eq<string?>(null, StoreCountry.FromLocale("C.UTF-8"));
            Eq<string?>(null, StoreCountry.FromLocale("en"));
            Eq<string?>(null, StoreCountry.FromLocale(null));
        }),
        ("Windows launchers: Ubisoft Connect, Battle.net, EA app and Amazon Games games from the installed programs list", () =>
        {
            var files = new Dictionary<string, string>
            {
                [Path.Combine(@"C:\Games\Battlefield 2042", "__Installer", "installerdata.xml")] =
                    "<DiPManifest><contentIDs><contentID>1010996</contentID><contentID>1010997</contentID></contentIDs></DiPManifest>",
            };
            var entries = new[]
            {
                new UninstallEntry("Uplay Install 635", "Assassin's Creed Valhalla", "Ubisoft", @"C:\Ubisoft\ACV\", null, null),
                new UninstallEntry("Overwatch", "Overwatch", "Blizzard Entertainment", @"C:\Program Files (x86)\Overwatch",
                    "\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=prometheus --displayname=\"Overwatch\"", null),
                new UninstallEntry("Battle.net", "Battle.net", "Blizzard Entertainment", @"C:\Program Files (x86)\Battle.net",
                    "\"C:\\Program Files (x86)\\Battle.net\\Battle.net Uninstaller.exe\" --uid=battle.net", null),
                new UninstallEntry("{EA-BF2042}", "Battlefield™ 2042", "Electronic Arts", @"C:\Games\Battlefield 2042", null, null),
                new UninstallEntry("{EA-APP}", "EA app", "Electronic Arts", @"C:\Program Files\Electronic Arts\EA Desktop", null, null),
                new UninstallEntry("{EA-NOFILE}", "Some EA Tool", "Electronic Arts", @"C:\Tools\EA", null, null),
                new UninstallEntry("AmazonGames/Tomb Raider", "Tomb Raider", "Amazon Games", @"C:\Amazon Games\Library\Tomb Raider",
                    "\"C:\\Users\\Sam\\AppData\\Local\\Amazon Games\\App\\Amazon Game Remover.exe\" -m Game -p amzn1.adg.product.5a8c6f2e-1234", null),
                new UninstallEntry("{7-ZIP}", "7-Zip", "Igor Pavlov", @"C:\Program Files\7-Zip", null, null),
            };
            var games = WindowsLaunchers.FromEntries(entries, files.ContainsKey, f => files[f], @"C:\Program Files (x86)\Battle.net\Battle.net.exe").ToList();
            Eq("ubisoft:635|battlenet:prometheus|ea:1010996|amazon:amzn1.adg.product.5a8c6f2e-1234", string.Join('|', games.Select(g => g.Id)));
            Eq("amazon-games://play/amzn1.adg.product.5a8c6f2e-1234", games[3].Launch.Url);
            Eq(LocalStore.Amazon, games[3].Store);
            Eq("uplay://launch/635/0", games[0].Launch.Url);
            Eq(LocalStore.Ubisoft, games[0].Store);
            Eq(@"C:\Ubisoft\ACV", games[0].InstallDir);
            Eq("--exec=launch Pro", games[1].Launch.Args![0]);
            Eq("origin2://game/launch?offerIds=1010996", games[2].Launch.Url);
            Eq("Battlefield™ 2042", games[2].Title);
            // Without Battle.net's own program: its link instead.
            Eq("battlenet://Pro", WindowsLaunchers.FromEntries(entries, files.ContainsKey, f => files[f], null).ToList()[1].Launch.Url);
            Eq("Battle.net", InstalledGames.StoreName(LocalStore.BattleNet));
        }),
    ];
}
