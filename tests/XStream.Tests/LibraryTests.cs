using XStream.Core.Xbox;

/// <summary>
/// One game library across the console and the cloud: matching installed games to the cloud catalogue, the
/// "not installed? play it in the cloud" row, the filter and search, and "On Living Room" on cloud games.
/// Sample data only, no network.
/// </summary>
static class LibraryTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static CloudGame Cloud(string titleId, string productId, string name, string publisher = "Xbox Game Studios") =>
        new(titleId, productId, name, publisher, null, null, null, Entitled: true, FreeToPlay: false, Genres: ["Shooter"]);

    // The cloud catalogue: Forza under a longer store name and a different product id, Halo by product id.
    private static readonly CloudGame[] Catalogue =
    [
        Cloud("FORZAHORIZON5", "9CLOUDFH5000", "Forza Horizon 5 Standard Edition"),
        Cloud("HALOINFINITE", "9NBLGGH4R315", "Halo Infinite™"),
        Cloud("FORTNITE", "BT5P2X999VH2", "Fortnite", "Epic Games"),
        Cloud("AVOWED", "9NAVOWED0000", "Avowed"),
        Cloud("DIABLOIV", "9NDIABLO4000", "Diablo® IV", "Blizzard Entertainment"),
    ];

    private static readonly ConsoleGame[] Installed =
    [
        new("1659804324", "9NKX70BBCDRN", "Forza Horizon 5", null, null),
        new("219630713", "9NBLGGH4R315", "Halo Infinite", null, null),
        new("1776474418", "9P2N57MC619K", "Another Game", null, null),
    ];

    private static readonly PlayedGame[] Recent =
    [
        new("219630713", "9NBLGGH4R315", "Halo Infinite"),   // installed: not suggested
        new("2030093255", "9NAVOWED0000", "Avowed"),          // console history, by product id
        new("1234", null, "Diablo IV"),                       // by name (no product id in history)
        new("FORTNITE", null, ""),                            // cloud history: the cloud title id
        new("555", "9NOTINCLOUD0", "Not In The Cloud"),       // not in the catalogue
        new("AVOWED", null, ""),                              // again from cloud history: listed once
    ];

    public static IEnumerable<(string, Action)> All =>
    [
        ("Library: names match without edition words, symbols or case", () =>
        {
            Eq("forza horizon 5", GameLibrary.NameKey("Forza Horizon 5 Standard Edition"));
            Eq("halo infinite", GameLibrary.NameKey("Halo Infinite™"));
            Eq("diablo iv", GameLibrary.NameKey("Diablo® IV"));
            Eq("minecraft", GameLibrary.NameKey("Minecraft for Windows 10"));
            Eq("sea of thieves", GameLibrary.NameKey("Sea of Thieves: Xbox Series X|S"));
            Eq("xbox one", GameLibrary.NameKey("Xbox One")); // never cut to nothing
        }),
        ("Library: installed games find their cloud version by product id, else by name", () =>
        {
            var cat = new CloudCatalogue(Catalogue);
            Eq("HALOINFINITE", cat.Find("9NBLGGH4R315", "Halo Infinite")?.TitleId);
            Eq("FORZAHORIZON5", cat.Find("9NKX70BBCDRN", "Forza Horizon 5")?.TitleId);
            Eq("FORTNITE", cat.Find(null, null, "fortnite")?.TitleId);
            Eq(null, cat.Find("9P2N57MC619K", "Another Game"));
            Eq(null, CloudCatalogue.Empty.Find("9NBLGGH4R315", "Halo Infinite"));
        }),
        ("Library: All marks cloud games and suggests recently played ones that aren't installed", () =>
        {
            var v = GameLibrary.Build(Installed, Recent, new CloudCatalogue(Catalogue));
            Eq(3, v.Installed.Count);
            Eq("FORZAHORIZON5", v.Installed[0].Cloud?.TitleId);
            Eq("HALOINFINITE", v.Installed[1].Cloud?.TitleId);
            Eq(null, v.Installed[2].Cloud);
            Eq("AVOWED,DIABLOIV,FORTNITE", string.Join(',', v.CloudOnly.Select(c => c.TitleId)));
            True(!v.Searching, "not searching");
        }),
        ("Library: the On console filter has no cloud row; Cloud keeps only games in the cloud", () =>
        {
            var cat = new CloudCatalogue(Catalogue);
            var console = GameLibrary.Build(Installed, Recent, cat, LibraryFilter.Console);
            Eq(3, console.Installed.Count);
            Eq(0, console.CloudOnly.Count);
            var cloud = GameLibrary.Build(Installed, Recent, cat, LibraryFilter.Cloud);
            Eq("Forza Horizon 5,Halo Infinite", string.Join(',', cloud.Installed.Select(e => e.Game.Name)));
            Eq(3, cloud.CloudOnly.Count);
        }),
        ("Library: search covers installed games and the whole cloud catalogue", () =>
        {
            var cat = new CloudCatalogue(Catalogue);
            var v = GameLibrary.Build(Installed, [], cat, query: "halo");
            Eq("Halo Infinite", string.Join(',', v.Installed.Select(e => e.Game.Name)));
            Eq(0, v.CloudOnly.Count); // Halo is installed: not offered again from the cloud
            var f = GameLibrary.Build(Installed, [], cat, query: "fort");
            Eq(0, f.Installed.Count);
            Eq("FORTNITE", f.CloudOnly.Single().TitleId);
            True(f.Searching, "searching");
            var epic = GameLibrary.Build(Installed, [], cat, query: "epic");
            Eq("FORTNITE", epic.CloudOnly.Single().TitleId); // publisher matches, like the Cloud page
            Eq(2, GameLibrary.Build(Installed, Recent, cat, maxCloudOnly: 2).CloudOnly.Count);
        }),
        ("Library: no cloud library leaves Your games as it was", () =>
        {
            var v = GameLibrary.Build(Installed, Recent, CloudCatalogue.Empty);
            Eq(3, v.Installed.Count);
            True(v.Installed.All(e => e.Cloud is null), "no cloud badges");
            Eq(0, v.CloudOnly.Count);
            Eq(0, GameLibrary.Build(Installed, Recent, CloudCatalogue.Empty, LibraryFilter.Cloud).Installed.Count);
        }),
        ("Library: cloud games say which console they're on, the first console listed winning", () =>
        {
            var index = new InstalledIndex([
                ("Living Room", Installed),
                ("Bedroom", [new ConsoleGame("1", "9NAVOWED0000", "Avowed", null, null), new ConsoleGame("2", "9X", "Halo Infinite", null, null)]),
            ]);
            Eq("Living Room", index.Find(Catalogue[1])?.Console);            // Halo: on both, the first wins
            Eq("Living Room", index.Find(Catalogue[0])?.Console);            // Forza: by name
            Eq("9NKX70BBCDRN", index.Find(Catalogue[0])?.Game.ProductId);    // the console's own id is what starts it
            Eq("Bedroom", index.Find(Catalogue[3])?.Console);
            Eq(null, index.Find(Catalogue[2]));
            Eq(null, new InstalledIndex([]).Find(Catalogue[1]));
        }),
    ];
}
