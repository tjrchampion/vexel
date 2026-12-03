using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>
/// Every app on this computer, for "Add an app" (Discord, Spotify, a browser, an emulator…): apps in /Applications,
/// ~/Applications and the system's own on a Mac; the Start menu's shortcuts on Windows; the application menu's entries
/// on Linux. Or any one program picked by hand (<see cref="FromPath"/>).
/// </summary>
public static class AppCatalog
{
    /// <summary>The apps, by name. Icons are left out (<see cref="IconFor"/> makes them, which is slow on a Mac).</summary>
    public static IReadOnlyList<InstalledGame> List()
    {
        IEnumerable<InstalledGame> found =
            OperatingSystem.IsMacOS() ? MacList()
            : OperatingSystem.IsWindows() ? WindowsList()
            : LinuxList();
        var names = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
        return found.Where(a => names.Add(a.Title)).OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>A program picked by hand: a Mac .app, a Windows .exe / shortcut, a Linux .desktop file, AppImage or program.</summary>
    public static InstalledGame? FromPath(string path)
    {
        path = path.TrimEnd('/', '\\');
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (OperatingSystem.IsMacOS() && ext == ".app" && Directory.Exists(path))
            return Added(path, name, new LocalLaunch(File: "/usr/bin/open", Args: [path]));
        if (!File.Exists(path)) return null;
        if (OperatingSystem.IsWindows())
            return ext is ".exe" or ".lnk" or ".url" or ".bat" or ".cmd" ? Added(path, name, new LocalLaunch(File: path, Shell: true)) : null;
        if (ext == ".desktop")
        {
            var entry = LinuxDesktopEntries.Parse(path, File.ReadAllText(path), gamesOnly: false);
            return entry is null ? null : entry with { Id = "added:" + path };
        }
        return Added(path, name, new LocalLaunch(File: path, WorkDir: Path.GetDirectoryName(path)));
    }

    /// <summary>The icon for an app from <see cref="List"/> (a Mac app's, converted once; a Linux entry's PNG), or null.</summary>
    public static string? IconFor(InstalledGame app, string cache)
    {
        if (app.ArtPath is not null) return app.ArtPath;
        if (OperatingSystem.IsMacOS() && app.Launch.Args is [var bundle] && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return MacApps.Icon(bundle, cache);
        return null;
    }

    private static InstalledGame Added(string path, string name, LocalLaunch launch, string? art = null) =>
        new("added:" + path, name, LocalStore.App, launch, art);

    /// <summary>A name fit to show, from a program's: "HollowKnight-Win64-Shipping" → "Hollow Knight". Public for tests.</summary>
    public static string GameTitle(string name)
    {
        string t = System.Text.RegularExpressions.Regex.Replace(name, @"[-_ ]?(Win(64|32|dows)?|Shipping|x64|x86|x86_64|Launcher|Setup|Final|Release)(?=[-_ ]|$)", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        t = System.Text.RegularExpressions.Regex.Replace(t.Replace('_', ' ').Replace('-', ' '), "(?<=[a-z])(?=[A-Z])", " ");
        t = string.Join(' ', t.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return t.Length > 1 ? t : name;
    }

    private static IEnumerable<InstalledGame> MacList()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var root in new[] { "/Applications", Path.Combine(home, "Applications"), "/System/Applications" })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var app in Bundles(root).Concat(Directory.GetDirectories(root).Where(d => !d.EndsWith(".app")).SelectMany(Bundles)))
            {
                string name = string.Join(' ', Path.GetFileNameWithoutExtension(app).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                yield return Added(app, name, new LocalLaunch(File: "/usr/bin/open", Args: [app]));
            }
        }

        static IEnumerable<string> Bundles(string dir)
        {
            try { return Directory.GetDirectories(dir, "*.app"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
    }

    private static readonly string[] NotApps = ["uninstall", "readme", "read me", "help", "website", "manual", "release notes", "license"];

    private static IEnumerable<InstalledGame> WindowsList()
    {
        var menus = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs"),
        };
        foreach (var menu in menus.Where(Directory.Exists))
        {
            IEnumerable<string> links;
            try { links = Directory.EnumerateFiles(menu, "*.lnk", SearchOption.AllDirectories).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var link in links)
            {
                string name = Path.GetFileNameWithoutExtension(link);
                if (NotApps.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase))) continue;
                yield return Added(link, name, new LocalLaunch(File: link, Shell: true));
            }
        }
    }

    private static IEnumerable<InstalledGame> LinuxList()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = LinuxDesktopEntries.Dirs(home).ToList();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in dirs.Where(Directory.Exists))
        {
            string[] files;
            try { files = Directory.GetFiles(dir, "*.desktop"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                if (!ids.Add(Path.GetFileName(file))) continue;
                InstalledGame? app = null;
                try { app = LinuxDesktopEntries.Parse(file, File.ReadAllText(file), dirs, gamesOnly: false); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                if (app is not null) yield return app with { Id = "added:" + file };
            }
        }
    }
}

/// <summary>
/// What you've changed about the installed games on Home (~/.xstream/home-apps.json): apps added by hand, and found
/// games you've hidden. Read once, written whenever it changes.
/// </summary>
public sealed class HomeApps
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _file;
    private Saved _saved;

    public HomeApps(string? file = null)
    {
        _file = file ?? Path.Combine(Config.AppPaths.Root, "home-apps.json");
        _saved = Load(_file);
    }

    public IReadOnlyList<InstalledGame> Added => _saved.Added;
    public IReadOnlySet<string> Hidden => _saved.Hidden;

    public void Add(InstalledGame app)
    {
        _saved.Added.RemoveAll(a => a.Id == app.Id);
        _saved.Added.Add(app);
        _saved.Hidden.Remove(app.Id);
        Save();
    }

    /// <summary>Takes it off Home: an added app is forgotten, a found game is hidden.</summary>
    public void Remove(string id)
    {
        if (_saved.Added.RemoveAll(a => a.Id == id) == 0) _saved.Hidden.Add(id);
        Save();
    }

    public void Rename(string id, string title)
    {
        int i = _saved.Added.FindIndex(a => a.Id == id);
        if (i < 0 || title.Trim().Length == 0) return;
        _saved.Added[i] = _saved.Added[i] with { Title = title.Trim() };
        Save();
    }

    public void Unhide(string id)
    {
        if (_saved.Hidden.Remove(id)) Save();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_saved, Json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    private static Saved Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is { } s)
                return new Saved { Added = s.Added ?? [], Hidden = s.Hidden ?? [] };
        }
        catch { /* start again */ }
        return new Saved();
    }

    private sealed class Saved
    {
        public List<InstalledGame> Added { get; set; } = [];
        public HashSet<string> Hidden { get; set; } = [];
    }
}
