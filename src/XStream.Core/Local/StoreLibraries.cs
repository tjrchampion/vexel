using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>
/// Epic Games Launcher (Windows, Mac): one JSON .item manifest per install in its Data/Manifests folder. Add-ons and
/// half-finished installs are skipped. Started through the launcher's own link, so it checks for updates first.
/// </summary>
public static class EpicLibrary
{
    public static IEnumerable<InstalledGame> Scan(IReadOnlyList<string> manifestDirs)
    {
        foreach (var dir in manifestDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.item"))
            {
                InstalledGame? g = null;
                try { g = Parse(File.ReadAllText(file)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
                if (g is not null) yield return g;
            }
        }
    }

    public static InstalledGame? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string? Str(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Flag(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        if (Str("AppName") is not { Length: > 0 } app || Str("DisplayName") is not { Length: > 0 } name) return null;
        if (Flag("bIsIncompleteInstall")) return null;
        if (Str("MainGameAppName") is { Length: > 0 } main && main != app) return null; // an add-on
        if (r.TryGetProperty("AppCategories", out var cats) && cats.ValueKind == JsonValueKind.Array)
        {
            var list = cats.EnumerateArray().Select(c => c.GetString() ?? "").ToList();
            if (list.Count > 0 && !list.Contains("games", StringComparer.OrdinalIgnoreCase)) return null;
        }
        string ns = Str("CatalogNamespace") ?? "", item = Str("CatalogItemId") ?? "";
        string url = ns.Length > 0 && item.Length > 0
            ? $"com.epicgames.launcher://apps/{Uri.EscapeDataString(ns)}%3A{Uri.EscapeDataString(item)}%3A{Uri.EscapeDataString(app)}?action=launch&silent=true"
            : $"com.epicgames.launcher://apps/{Uri.EscapeDataString(app)}?action=launch&silent=true";
        return new InstalledGame("epic:" + app, name, LocalStore.Epic, LocalLaunch.Link(url), InstallDir: Str("InstallLocation"));
    }
}

/// <summary>
/// GOG games on Windows, from the registry entries GOG's installers write (with or without GOG Galaxy). GOG games have
/// no DRM, so they're started directly, the way their Start-menu shortcut does.
/// </summary>
public static class GogLibrary
{
    public static IEnumerable<InstalledGame> Scan()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var list = new List<InstalledGame>();
        foreach (var path in new[] { @"SOFTWARE\WOW6432Node\GOG.com\Games", @"SOFTWARE\GOG.com\Games" })
        {
            using var games = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            if (games is null) continue;
            foreach (var id in games.GetSubKeyNames())
            {
                using var k = games.OpenSubKey(id);
                if (k is null) continue;
                string? S(string name) => k.GetValue(name) as string;
                if (S("gameName") is not { Length: > 0 } name || S("exe") is not { Length: > 0 } exe || !File.Exists(exe)) continue;
                if (S("dependsOn") is { Length: > 0 }) continue; // a DLC
                var args = S("launchParam") is { Length: > 0 } p ? SplitArgs(p) : [];
                string? wd = S("workingDir") is { Length: > 0 } w ? w : S("path");
                list.Add(new InstalledGame("gog:" + id, name, LocalStore.Gog, new LocalLaunch(File: exe, Args: args, WorkDir: wd), InstallDir: S("path")));
            }
        }
        return list;
    }

    /// <summary>Splits a Windows command line's arguments (double quotes group, as the GOG entries write them).</summary>
    public static List<string> SplitArgs(string s)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false, any = false;
        foreach (char c in s)
        {
            if (c == '"') { inQuotes = !inQuotes; any = true; }
            else if (char.IsWhiteSpace(c) && !inQuotes) { if (cur.Length > 0 || any) list.Add(cur.ToString()); cur.Clear(); any = false; }
            else cur.Append(c);
        }
        if (cur.Length > 0 || any) list.Add(cur.ToString());
        return list;
    }
}

/// <summary>
/// Heroic Games Launcher (Epic, GOG and Amazon games, plus games added to it by hand) on Linux, the Deck, Mac and
/// Windows. Heroic's library caches list every game it knows with is_installed; Legendary's installed.json is checked
/// too, as the cache can lag behind an install. Started through heroic://launch, so Heroic sets up Wine or Proton.
/// </summary>
public static class HeroicLibrary
{
    private static readonly (string File, string Runner)[] Caches =
    [
        (Path.Combine("store_cache", "legendary_library.json"), "legendary"),
        (Path.Combine("store_cache", "gog_library.json"), "gog"),
        (Path.Combine("store_cache", "nile_library.json"), "nile"),
        (Path.Combine("sideload_apps", "library.json"), "sideload"),
    ];

    public static IEnumerable<InstalledGame> Scan(IReadOnlyList<string> configDirs)
    {
        var found = new Dictionary<string, InstalledGame>();
        foreach (var dir in configDirs.Where(Directory.Exists))
        {
            foreach (var (file, runner) in Caches)
                foreach (var g in FromCache(Path.Combine(dir, file), runner))
                    found.TryAdd(g.Id, g);
            foreach (var g in FromLegendary(Path.Combine(dir, "legendaryConfig", "legendary", "installed.json")))
                found.TryAdd(g.Id, g);
        }
        return found.Values;
    }

    public static InstalledGame Game(string runner, string appName, string title, string? art = null, string? installDir = null) =>
        new($"heroic:{runner}:{appName}", title, LocalStore.Heroic,
            LocalLaunch.Link($"heroic://launch?appName={Uri.EscapeDataString(appName)}&runner={runner}"), art, InstallDir: installDir);

    private static string? InstallPath(JsonElement e) =>
        e.TryGetProperty("install_path", out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } s ? s : null;

    /// <summary>Every installed game in one of Heroic's library files, wherever in the file the list is.</summary>
    public static IEnumerable<InstalledGame> FromCache(string path, string runner)
    {
        JsonDocument doc;
        try { if (!File.Exists(path)) yield break; doc = JsonDocument.Parse(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { yield break; }
        using (doc)
        {
            var list = new List<InstalledGame>();
            Walk(doc.RootElement, runner, list, 0);
            foreach (var g in list) yield return g;
        }
    }

    private static void Walk(JsonElement e, string runner, List<InstalledGame> into, int depth)
    {
        if (depth > 6) return;
        if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Walk(x, runner, into, depth + 1); return; }
        if (e.ValueKind != JsonValueKind.Object) return;
        if (e.TryGetProperty("app_name", out var app) && app.ValueKind == JsonValueKind.String
            && e.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
        {
            bool installed = e.TryGetProperty("is_installed", out var i) && i.ValueKind == JsonValueKind.True;
            bool dlc = e.TryGetProperty("install", out var inst) && inst.ValueKind == JsonValueKind.Object
                       && inst.TryGetProperty("is_dlc", out var d) && d.ValueKind == JsonValueKind.True;
            string r = e.TryGetProperty("runner", out var rr) && rr.ValueKind == JsonValueKind.String ? rr.GetString()! : runner;
            if (installed && !dlc && app.GetString() is { Length: > 0 } a)
                into.Add(Game(r, a, title.GetString()!, LocalArt(e),
                    inst.ValueKind == JsonValueKind.Object ? InstallPath(inst) : InstallPath(e)));
            return;
        }
        foreach (var p in e.EnumerateObject()) Walk(p.Value, runner, into, depth + 1);
    }

    /// <summary>Art Heroic keeps on disk (sideloaded games); the stores' art is web addresses, left for later.</summary>
    private static string? LocalArt(JsonElement e)
    {
        foreach (var k in new[] { "art_square", "art_cover" })
            if (e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s)
            {
                string p = s.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? Uri.UnescapeDataString(s[7..]) : s;
                if (Path.IsPathFullyQualified(p) && File.Exists(p)) return p;
            }
        return null;
    }

    /// <summary>Legendary's own list of installed Epic games: { "appName": { "title": …, "is_dlc": … } }.</summary>
    public static IEnumerable<InstalledGame> FromLegendary(string path)
    {
        var list = new List<InstalledGame>();
        try
        {
            if (!File.Exists(path)) return list;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return list;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value;
                if (v.ValueKind != JsonValueKind.Object) continue;
                if (v.TryGetProperty("is_dlc", out var d) && d.ValueKind == JsonValueKind.True) continue;
                string title = v.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : p.Name;
                list.Add(Game("legendary", p.Name, title, installDir: InstallPath(v)));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return list;
    }
}
