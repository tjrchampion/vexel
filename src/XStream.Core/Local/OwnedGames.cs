using System.Text;
using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>A game you own in a store on this computer, whether or not it's installed.</summary>
/// <param name="Id">As <see cref="InstalledGame.Id"/> ("steam:620", "epic:Fortnite", "gog:…", "heroic:gog:…", "amazon:…").</param>
/// <param name="Install">Opens the store's own install step.</param>
/// <param name="ArtPath">Box art on disk, when the store keeps it.</param>
/// <param name="ArtUrls">Where its art can be fetched, best first.</param>
public sealed record OwnedGame(string Id, string Title, LocalStore Store, LocalLaunch Install, string? ArtPath = null, string? HeroPath = null,
    IReadOnlyList<string>? ArtUrls = null, DateTimeOffset? LastPlayed = null, TimeSpan? Playtime = null);

/// <summary>
/// The games you own, from what the stores' own programs keep on this computer: Steam, the Epic Games Launcher, GOG Galaxy,
/// Heroic and Amazon Games. No sign-in, no password, and nothing asked of any server. What a store hasn't cached isn't seen.
/// Ubisoft Connect, the EA app, Battle.net and the Xbox app keep no list Vexel can read.
/// </summary>
public static class OwnedGames
{
    public static IReadOnlyList<OwnedGame> Scan(LocalPaths? paths = null, Action<string>? log = null)
    {
        paths ??= LocalPaths.ForThisComputer();
        var all = new List<OwnedGame>();
        void Add(string what, Func<IEnumerable<OwnedGame>> scan)
        {
            try { all.AddRange(scan()); }
            catch (Exception e) { log?.Invoke($"Owned games: couldn't read {what}: {e.Message}"); }
        }
        foreach (var root in paths.SteamRoots) Add("Steam", () => Steam(root));
        foreach (var dir in paths.EpicManifestDirs) Add("Epic", () => Epic(Path.Combine(Path.GetDirectoryName(dir)!, "Catalog", "catcache.bin")));
        if (GalaxyDb.Path is { } galaxy) Add("GOG Galaxy", () => GalaxyDb.Owned(galaxy));
        foreach (var dir in paths.HeroicDirs) Add("Heroic", () => Heroic(dir));
        if (AmazonDb is { } amazon) Add("Amazon Games", () => Amazon(amazon));
        return all.Where(g => !string.IsNullOrWhiteSpace(g.Title)).DistinctBy(g => g.Id).OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Games in the packages this computer's Steam accounts have that run here (Linux: Windows games too, with Proton).</summary>
    public static IEnumerable<OwnedGame> Steam(string root)
    {
        string info = Path.Combine(root, "appcache", "appinfo.vdf"), packages = Path.Combine(root, "appcache", "packageinfo.vdf");
        if (!File.Exists(info) || !File.Exists(packages)) yield break;
        var ids = SteamAppInfo.Packages(File.ReadAllBytes(packages));
        var apps = SteamAppInfo.Apps(File.ReadAllBytes(info), ids);
        var usage = SteamLibrary.Usage(root);
        foreach (var a in apps.Values)
        {
            if (a.Type != "game" || SteamLibrary.IsTool(a.Id, a.Name) || !RunsHere(a.Systems)) continue;
            usage.TryGetValue(a.Id, out var u);
            var (art, hero) = SteamLibrary.Art(root, a.Id);
            yield return new OwnedGame("steam:" + a.Id, a.Name, LocalStore.Steam, LocalLaunch.Link("steam://install/" + a.Id), art, hero, SteamArt(a.Id),
                InstalledGames.FromUnix(u.LastPlayed), u.Minutes > 0 ? TimeSpan.FromMinutes(u.Minutes) : null);
        }
    }

    private static bool RunsHere(string systems) => systems.Length == 0 || !OperatingSystem.IsMacOS() || systems.Contains("macos", StringComparison.Ordinal);

    /// <summary>A Steam game's art on Steam's own servers: wide, then box art.</summary>
    public static IReadOnlyList<string> SteamArt(string appId) =>
    [
        $"https://shared.steamstatic.com/store_item_assets/steam/apps/{appId}/header.jpg",
        $"https://shared.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg",
    ];

    /// <summary>The Epic Games Launcher's catalogue cache: base64 JSON of what the account has.</summary>
    public static IEnumerable<OwnedGame> Epic(string file)
    {
        if (!File.Exists(file)) return [];
        return ParseEpic(Encoding.UTF8.GetString(Convert.FromBase64String(File.ReadAllText(file).Trim())));
    }

    /// <summary>Public for tests.</summary>
    public static IEnumerable<OwnedGame> ParseEpic(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<OwnedGame>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || Text(e, "title") is not { Length: > 0 } title || Text(e, "id") is not { Length: > 0 } item || Text(e, "namespace") is not { Length: > 0 } ns) continue;
            if (ns == "ue") continue; // Unreal Engine's marketplace
            if (e.TryGetProperty("mainGameItem", out var main) && main.ValueKind == JsonValueKind.Object && Text(main, "id") is { Length: > 0 }) continue; // an add-on
            var cats = Items(e, "categories").Select(c => Text(c, "path") ?? "").ToList();
            if (!cats.Contains("games") || cats.Contains("addons") || cats.Any(c => c.StartsWith("addons/", StringComparison.Ordinal))) continue;
            string? app = Items(e, "releaseInfo").Select(r => Text(r, "appId")).FirstOrDefault(a => a is { Length: > 0 });
            if (app is null) continue;
            string? Image(string type) => Items(e, "keyImages").Where(k => Text(k, "type") == type).Select(k => Text(k, "url")).FirstOrDefault(IsHttps);
            string id = $"{Uri.EscapeDataString(ns)}%3A{Uri.EscapeDataString(item)}%3A{Uri.EscapeDataString(app)}";
            list.Add(new OwnedGame("epic:" + app, title, LocalStore.Epic, LocalLaunch.Link($"com.epicgames.launcher://apps/{id}?action=install"),
                ArtUrls: new[] { Image("DieselGameBox"), Image("DieselGameBoxTall") }.OfType<string>().ToList()));
        }
        return list;
    }

    /// <summary>Everything in Heroic's library lists; a game it has but hasn't installed, Heroic offers to install when it's opened.</summary>
    public static IEnumerable<OwnedGame> Heroic(string dir)
    {
        var list = new List<OwnedGame>();
        foreach (var (file, runner) in new[] { ("legendary_library.json", "legendary"), ("gog_library.json", "gog"), ("nile_library.json", "nile") })
        {
            string path = Path.Combine(dir, "store_cache", file);
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                Walk(doc.RootElement, runner, list, 0);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return list;

        static void Walk(JsonElement e, string runner, List<OwnedGame> into, int depth)
        {
            if (depth > 6) return;
            if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Walk(x, runner, into, depth + 1); return; }
            if (e.ValueKind != JsonValueKind.Object) return;
            if (Text(e, "app_name") is { Length: > 0 } app && Text(e, "title") is { Length: > 0 } title)
            {
                if (e.TryGetProperty("install", out var i) && i.ValueKind == JsonValueKind.Object && i.TryGetProperty("is_dlc", out var dlc) && dlc.ValueKind == JsonValueKind.True) return;
                var g = HeroicLibrary.Game(runner, app, title);
                into.Add(new OwnedGame(g.Id, title, LocalStore.Heroic, g.Launch, ArtUrls: new[] { Text(e, "art_cover"), Text(e, "art_square") }.Where(IsHttps).OfType<string>().ToList()));
                return;
            }
            foreach (var p in e.EnumerateObject()) Walk(p.Value, runner, into, depth + 1);
        }
    }

    private static string? AmazonDb => OperatingSystem.IsWindows()
        && Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amazon Games", "Data", "Games", "Sql", "GameProductInfo.sqlite") is var p && File.Exists(p) ? p : null;

    /// <summary>Amazon Games' list of what the account has; opening one offers to install it.</summary>
    public static IEnumerable<OwnedGame> Amazon(string file)
    {
        using var db = new Sqlite(file);
        var columns = db.Query("SELECT name FROM pragma_table_info('DbSet')").Select(r => r[0] ?? "").ToList();
        if (!columns.Contains("ProductTitle") || !columns.Contains("ProductIdStr")) return [];
        string? icon = columns.Contains("ProductIconUrl") ? "ProductIconUrl" : null;
        return db.Query($"SELECT ProductIdStr, ProductTitle, {icon ?? "NULL"} FROM DbSet").Where(r => r[0] is { Length: > 0 } && r[1] is { Length: > 0 })
            .Select(r => new OwnedGame("amazon:" + r[0], r[1]!, LocalStore.Amazon, LocalLaunch.Link("amazon-games://play/" + r[0]), ArtUrls: IsHttps(r[2]) ? [r[2]!] : null)).ToList();
    }

    internal static bool IsHttps(string? u) => u is not null && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    internal static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];
}

/// <summary>
/// GOG Galaxy's database (galaxy-2.0.db): the GOG games you own, and how many achievements you have in every game Galaxy
/// knows, including other platforms connected to it. Only read.
/// </summary>
public static class GalaxyDb
{
    public static string? Path
    {
        get
        {
            string? p = OperatingSystem.IsWindows() ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GOG.com", "Galaxy", "storage", "galaxy-2.0.db")
                : OperatingSystem.IsMacOS() ? "/Users/Shared/GOG.com/Galaxy/Storage/galaxy-2.0.db" : null;
            return p is not null && File.Exists(p) ? p : null;
        }
    }

    public static IEnumerable<OwnedGame> Owned(string file)
    {
        using var db = new Sqlite(file);
        var titles = Pieces(db, "title", "originalTitle");
        var images = Pieces(db, "originalImages");
        var list = new List<OwnedGame>();
        foreach (var row in db.Query("SELECT DISTINCT releaseKey FROM LibraryReleases WHERE releaseKey LIKE 'gog\\_%' ESCAPE '\\'"))
        {
            if (row[0] is not { } key || key[4..] is not { Length: > 0 } id || Title(titles.GetValueOrDefault(key)) is not { Length: > 0 } title) continue;
            list.Add(new OwnedGame("gog:" + id, title, LocalStore.Gog, LocalLaunch.Link("goggalaxy://openGameView/" + id), ArtUrls: Images(images.GetValueOrDefault(key))));
        }
        return list;
    }

    private static Dictionary<string, string> Pieces(Sqlite db, params string[] types)
    {
        var map = new Dictionary<string, string>();
        foreach (var t in types)
            foreach (var r in db.Query($"SELECT p.releaseKey, p.value FROM GamePieces p JOIN GamePieceTypes t ON t.id = p.gamePieceTypeId WHERE t.type = '{t}'"))
                if (r[0] is { } k && r[1] is { } v) map.TryAdd(k, v);
        return map;
    }

    /// <summary>Public for tests.</summary>
    public static string? Title(string? json) => Json(json, e => OwnedGames.Text(e, "title"));

    private static IReadOnlyList<string> Images(string? json) => Json(json, e => new[] { "background", "verticalCover", "squareIcon" }
        .Select(n => OwnedGames.Text(e, n)).Where(OwnedGames.IsHttps).OfType<string>().ToList()) ?? [];

    /// <summary>{"all":57,"unlocked":9}. Public for tests.</summary>
    public static AchievementSummary? Count(string? json) => Json(json, e =>
        e.TryGetProperty("all", out var a) && a.TryGetInt32(out int all) && all > 0 && e.TryGetProperty("unlocked", out var u) && u.TryGetInt32(out int got)
            ? new AchievementSummary(Math.Clamp(got, 0, all), all, []) : null);

    private static T? Json<T>(string? json, Func<JsonElement, T?> read) where T : class
    {
        if (json is null) return null;
        try { using var doc = JsonDocument.Parse(json); return doc.RootElement.ValueKind == JsonValueKind.Object ? read(doc.RootElement) : null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Your achievements in a game, by name: the platform you have the most in.</summary>
    public static AchievementSummary? Achievements(string file, string title)
    {
        using var db = new Sqlite(file);
        string key = Xbox.GameLibrary.NameKey(title);
        var titles = Pieces(db, "title", "originalTitle");
        return Pieces(db, "myAchievementsCount").Where(p => Title(titles.GetValueOrDefault(p.Key)) is { } t && Xbox.GameLibrary.NameKey(t) == key)
            .Select(p => Count(p.Value)).OfType<AchievementSummary>().OrderByDescending(a => a.Unlocked).FirstOrDefault();
    }
}

/// <summary>Taking a game off this computer: always through its own store or the system, which asks first.</summary>
public static class Uninstall
{
    /// <summary>What the choice is called, and what it opens (null: nothing to offer).</summary>
    public static (string Text, LocalLaunch Launch)? For(InstalledGame g)
    {
        string id = g.Id[(g.Id.IndexOf(':') + 1)..];
        switch (g.Store)
        {
            case LocalStore.Steam: return ("Uninstall", LocalLaunch.Link("steam://uninstall/" + id));
            case LocalStore.Epic: return ("Uninstall in Epic Games", LocalLaunch.Link("com.epicgames.launcher://store/library"));
            case LocalStore.Heroic: return ("Uninstall in Heroic", LocalLaunch.Link("heroic://ping"));
            case LocalStore.App when OperatingSystem.IsMacOS() && g.InstallDir is { } app: return ("Show in Finder", new LocalLaunch(File: "/usr/bin/open", Args: ["-R", app]));
        }
        if (!OperatingSystem.IsWindows() || g.Id.StartsWith("added:", StringComparison.Ordinal)) return null;
        // Windows' own list of installed programs has GOG's, Ubisoft's, EA's, Battle.net's, Amazon's and the Xbox app's.
        return ("Uninstall in Windows settings", LocalLaunch.Link("ms-settings:appsfeatures"));
    }
}
