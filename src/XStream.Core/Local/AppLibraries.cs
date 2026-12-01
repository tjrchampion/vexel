using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace XStream.Core.Local;

/// <summary>
/// Games installed as Mac apps (the App Store, itch, direct downloads): apps in /Applications and ~/Applications whose
/// category is Games, found with Spotlight. Steam's and other stores' own copies, and game launchers, are left to their
/// stores. The app's icon becomes its art (converted once to PNG with sips and kept in the cache).
/// </summary>
public static class MacApps
{
    private static readonly string[] Launchers = ["Steam.app", "Epic Games Launcher.app", "Heroic.app", "Vexel.app", "Games.app", "GOG Galaxy.app"];

    public static IEnumerable<InstalledGame> Scan(string artCache)
    {
        if (!OperatingSystem.IsMacOS()) return [];
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots = ["/Applications/", Path.Combine(home, "Applications") + "/"];
        var output = Run("/usr/bin/mdfind", ["-0", "kMDItemAppStoreCategoryType == 'public.app-category.*games'"]);
        if (output is null) return [];
        var list = new List<InstalledGame>();
        foreach (var app in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!app.EndsWith(".app", StringComparison.OrdinalIgnoreCase) || !roots.Any(r => app.StartsWith(r, StringComparison.Ordinal))) continue;
            // Only apps at the top of a folder there, or one folder down ("/Applications/Games/X.app"), not apps inside apps.
            string rel = app[roots.First(r => app.StartsWith(r, StringComparison.Ordinal)).Length..];
            if (rel.Count(c => c == '/') > 1 || rel.Contains(".app/", StringComparison.OrdinalIgnoreCase)) continue;
            if (Launchers.Contains(Path.GetFileName(app), StringComparer.OrdinalIgnoreCase) || !Directory.Exists(app)) continue;
            string name = string.Join(' ', Path.GetFileNameWithoutExtension(app).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            list.Add(new InstalledGame("app:" + app, name, LocalStore.App, new LocalLaunch(File: "/usr/bin/open", Args: [app]), Icon(app, artCache), InstallDir: app));
        }
        return list;
    }

    /// <summary>The app's icon as a PNG in the cache (made once; null when the app has none sips can read).</summary>
    public static string? Icon(string app, string cache)
    {
        try
        {
            string png = Path.Combine(cache, Hash(app) + ".png");
            if (File.Exists(png)) return png;
            string plist = Path.Combine(app, "Contents", "Info.plist");
            string? icon = Run("/usr/bin/plutil", ["-extract", "CFBundleIconFile", "raw", "-o", "-", plist])?.Trim();
            if (string.IsNullOrEmpty(icon)) return null;
            if (!icon.EndsWith(".icns", StringComparison.OrdinalIgnoreCase)) icon += ".icns";
            string icns = Path.Combine(app, "Contents", "Resources", icon);
            if (!File.Exists(icns)) return null;
            Directory.CreateDirectory(cache);
            Run("/usr/bin/sips", ["-s", "format", "png", "--resampleHeightWidthMax", "512", icns, "--out", png]);
            return File.Exists(png) ? png : null;
        }
        catch { return null; }
    }

    internal static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16].ToLowerInvariant();

    internal static string? Run(string exe, IEnumerable<string> args, int timeoutMs = 10_000)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? read.Result : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// Games in the Linux application menu: .desktop entries with the Game category (native games, emulators, Lutris and
/// itch shortcuts, Flatpak games). Entries that start a Steam or Heroic game are left to those stores, and the stores
/// themselves aren't listed. The entry's icon, when it's a PNG, is its art.
/// </summary>
public static class LinuxDesktopEntries
{
    private static readonly string[] Launchers =
    [
        "steam.desktop", "com.valvesoftware.steam.desktop", "com.heroicgameslauncher.hgl.desktop", "heroic.desktop",
        "net.lutris.lutris.desktop", "lutris.desktop", "io.github.tjrchampion.vexel.desktop", "vexel.desktop",
    ];

    public static IEnumerable<string> Dirs(string home)
    {
        var data = !LocalPaths.InFlatpak && Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d ? d : Path.Combine(home, ".local", "share");
        yield return Path.Combine(data, "applications");
        yield return Path.Combine(data, "flatpak", "exports", "share", "applications");
        yield return "/var/lib/flatpak/exports/share/applications";
        // Inside Vexel's Flatpak the host's /usr is at /run/host/usr.
        var sys = LocalPaths.InFlatpak ? "/run/host/usr/local/share:/run/host/usr/share"
            : Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } x ? x : "/usr/local/share:/usr/share";
        foreach (var s in sys.Split(':', StringSplitOptions.RemoveEmptyEntries)) yield return Path.Combine(s, "applications");
    }

    public static IEnumerable<InstalledGame> Scan(IReadOnlyList<string> dirs)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal); // an id in an earlier folder hides the same id later, per the spec
        var list = new List<InstalledGame>();
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            string[] files;
            try { files = Directory.GetFiles(dir, "*.desktop"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                if (!ids.Add(Path.GetFileName(file))) continue;
                string text;
                try { text = File.ReadAllText(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (Parse(file, text, dirs) is { } g) list.Add(g);
            }
        }
        return list;
    }

    /// <summary>A desktop entry as a game (<paramref name="gamesOnly"/>: only with the Game category, and not a store or a
    /// store's shortcut), or as any app.</summary>
    public static InstalledGame? Parse(string file, string text, IReadOnlyList<string>? iconDirs = null, bool gamesOnly = true)
    {
        if (gamesOnly && Launchers.Contains(Path.GetFileName(file).ToLowerInvariant())) return null;
        var e = Entry(text);
        string? V(string k) => e.TryGetValue(k, out var v) ? v : null;
        if (V("Type") != "Application" || V("Name") is not { Length: > 0 } name || V("Exec") is not { Length: > 0 } exec) return null;
        if (V("NoDisplay") == "true" || V("Hidden") == "true") return null;
        var cats = (V("Categories") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (gamesOnly && !cats.Contains("Game")) return null;
        if (gamesOnly && (exec.Contains("steam://", StringComparison.OrdinalIgnoreCase) || exec.Contains("heroic://", StringComparison.OrdinalIgnoreCase))) return null;
        string cmd = StripFieldCodes(exec);
        string? art = V("Icon") is { Length: > 0 } icon ? IconPath(icon, iconDirs) : null;
        return new InstalledGame("desktop:" + Path.GetFileName(file), name, LocalStore.App,
            new LocalLaunch(File: "/bin/sh", Args: ["-c", cmd], WorkDir: V("Path")), art);
    }

    /// <summary>The [Desktop Entry] group's keys (the untranslated ones).</summary>
    public static Dictionary<string, string> Entry(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        bool inEntry = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (line[0] == '[') { inEntry = line == "[Desktop Entry]"; continue; }
            if (!inEntry) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string k = line[..eq].Trim();
            if (k.Contains('[')) continue;
            map.TryAdd(k, line[(eq + 1)..].Trim());
        }
        return map;
    }

    /// <summary>Removes %f, %U and the other field codes (Vexel passes no files), leaving %% as %.</summary>
    public static string StripFieldCodes(string exec)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < exec.Length; i++)
        {
            if (exec[i] == '%' && i + 1 < exec.Length)
            {
                if (exec[i + 1] == '%') sb.Append('%');
                i++;
                continue;
            }
            sb.Append(exec[i]);
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>A PNG for an Icon= value: the path itself, or the biggest one in the hicolor theme or pixmaps.</summary>
    private static string? IconPath(string icon, IReadOnlyList<string>? appDirs)
    {
        if (Path.IsPathFullyQualified(icon)) return icon.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(icon) ? icon : null;
        foreach (var share in (appDirs ?? []).Select(d => Path.GetDirectoryName(d)!).Where(d => d is not null).Distinct())
        {
            foreach (var size in new[] { "512x512", "256x256", "128x128", "96x96", "64x64" })
            {
                var p = Path.Combine(share, "icons", "hicolor", size, "apps", icon + ".png");
                if (File.Exists(p)) return p;
            }
            var pix = Path.Combine(share, "pixmaps", icon + ".png");
            if (File.Exists(pix)) return pix;
        }
        return null;
    }
}
