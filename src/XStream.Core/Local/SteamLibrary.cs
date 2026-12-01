namespace XStream.Core.Local;

/// <summary>
/// Steam games installed on this computer: every library folder in steamapps/libraryfolders.vdf (other drives, the
/// Deck's SD card), each appmanifest_*.acf there that's fully installed, art from Steam's own library cache, and when
/// it was last played and for how long from each account's localconfig.vdf. Started with steam://rungameid/, so
/// Steam counts the time and syncs saves as usual.
/// </summary>
public static class SteamLibrary
{
    private const int FullyInstalled = 4;

    /// <summary>Steam's own tools that live in steamapps like games (Proton, runtimes, redistributables).</summary>
    private static readonly string[] ToolPrefixes = ["Proton ", "Proton-", "Steam Linux Runtime", "Steamworks Common", "SteamVR", "Steam Audio"];
    private static readonly HashSet<string> ToolIds = ["228980", "1070560", "1391110", "1628350", "1493710", "1887720", "1826330", "2180100", "250820"];

    public static IEnumerable<InstalledGame> Scan(IReadOnlyList<string> roots)
    {
        var seen = new HashSet<string>();
        foreach (var root in roots)
        {
            var usage = Usage(root);
            foreach (var lib in LibraryFolders(root))
            {
                string steamapps = Path.Combine(lib, "steamapps");
                string[] manifests;
                try { manifests = Directory.Exists(steamapps) ? Directory.GetFiles(steamapps, "appmanifest_*.acf") : []; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                foreach (var m in manifests)
                {
                    var app = TextVdf.Load(m)?.Child("AppState");
                    if (app?["appid"] is not { Length: > 0 } id || app["name"] is not { Length: > 0 } name) continue;
                    if (((app.Long("StateFlags") ?? 0) & FullyInstalled) == 0) continue;
                    if (IsTool(id, name) || !seen.Add(id)) continue;
                    usage.TryGetValue(id, out var u);
                    var (art, hero) = Art(root, id);
                    var last = InstalledGames.FromUnix(Math.Max(u.LastPlayed, app.Long("LastPlayed") ?? 0));
                    yield return new InstalledGame("steam:" + id, name, LocalStore.Steam, LocalLaunch.Link("steam://rungameid/" + id),
                        art, hero, last, u.Minutes > 0 ? TimeSpan.FromMinutes(u.Minutes) : null,
                        app["installdir"] is { Length: > 0 } dir ? Path.Combine(steamapps, "common", dir) : null);
                }
            }
        }
    }

    public static bool IsTool(string id, string name) =>
        ToolIds.Contains(id) || ToolPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every library folder Steam knows (the Steam folder itself first).</summary>
    public static IReadOnlyList<string> LibraryFolders(string root)
    {
        var list = new List<string> { root };
        var vdf = TextVdf.Load(Path.Combine(root, "steamapps", "libraryfolders.vdf")) ?? TextVdf.Load(Path.Combine(root, "config", "libraryfolders.vdf"));
        if (vdf?.Child("libraryfolders") is { } folders)
            foreach (var (_, f) in folders.Children)
                if (f["path"] is { Length: > 0 } p && !list.Any(x => SamePath(x, p)))
                    list.Add(p);
        return list;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>Last played (Unix seconds) and minutes played per app id, the most any account on this computer has.</summary>
    public static Dictionary<string, (long LastPlayed, long Minutes)> Usage(string root)
    {
        var map = new Dictionary<string, (long, long)>();
        foreach (var dir in Steam.SteamShortcuts.UserConfigDirs(root))
        {
            var apps = TextVdf.Load(Path.Combine(dir, "localconfig.vdf"))?.Path("UserLocalConfigStore", "Software", "Valve", "Steam", "apps");
            if (apps is null) continue;
            foreach (var (id, a) in apps.Children)
            {
                long last = a.Long("LastPlayed") ?? 0, mins = a.Long("Playtime") ?? 0;
                map[id] = map.TryGetValue(id, out var had) ? (Math.Max(had.Item1, last), Math.Max(had.Item2, mins)) : (last, mins);
            }
        }
        return map;
    }

    /// <summary>
    /// Box art and wide art from appcache/librarycache: newer Steam keeps &lt;appid&gt;/library_600x900.jpg (sometimes a
    /// folder deeper), older Steam &lt;appid&gt;_library_600x900.jpg.
    /// </summary>
    public static (string? Portrait, string? Hero) Art(string root, string id)
    {
        string cache = Path.Combine(root, "appcache", "librarycache");
        string? Find(params string[] names)
        {
            foreach (var n in names)
            {
                var flat = Path.Combine(cache, $"{id}_{n}");
                if (File.Exists(flat)) return flat;
                var inDir = Path.Combine(cache, id, n);
                if (File.Exists(inDir)) return inDir;
            }
            var dir = Path.Combine(cache, id);
            try
            {
                if (Directory.Exists(dir))
                    foreach (var n in names)
                        if (Directory.EnumerateFiles(dir, n, SearchOption.AllDirectories).FirstOrDefault() is { } deep) return deep;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return null;
        }
        return (Find("library_600x900.jpg", "library_600x900_2x.jpg"), Find("library_hero.jpg", "header.jpg", "library_header.jpg"));
    }
}
