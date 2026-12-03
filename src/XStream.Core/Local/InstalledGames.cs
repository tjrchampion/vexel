using System.Diagnostics;
using XStream.Core.Xbox;

namespace XStream.Core.Local;

/// <summary>Which store or launcher a game installed on this computer came from.</summary>
public enum LocalStore { Steam, Epic, Gog, Heroic, App, Xbox, Ubisoft, Ea, BattleNet, Amazon, Emulator }

/// <summary>
/// How to start an installed game: through its store's own link (steam://rungameid/…, com.epicgames.launcher://…,
/// heroic://launch…), so the store keeps handling updates, DRM, cloud saves and its own playtime; or, for a game no
/// store manages (GOG without Galaxy, a Mac app, a Linux desktop entry), the program itself.
/// </summary>
/// <param name="Url">A link handed to the system to open.</param>
/// <param name="File">A program to run, when there's no link.</param>
/// <param name="Args">Its arguments.</param>
/// <param name="WorkDir">The folder to run it in.</param>
/// <param name="Shell">Open <paramref name="File"/> the way double-clicking it would (a Windows shortcut, .url or .exe).</param>
public sealed record LocalLaunch(string? Url = null, string? File = null, IReadOnlyList<string>? Args = null, string? WorkDir = null, bool Shell = false)
{
    public static LocalLaunch Link(string url) => new(Url: url);
}

/// <summary>A game installed on this computer.</summary>
/// <param name="Id">Unique and stable: "steam:2332260", "epic:Fortnite", "gog:1207658924", "heroic:gog:1456460669", "app:/Applications/X.app",
/// "added:/Applications/Discord.app" (an app added by hand).</param>
/// <param name="Title">Its name.</param>
/// <param name="Store">Where it came from.</param>
/// <param name="Launch">How to start it.</param>
/// <param name="ArtPath">Box art (portrait) on disk, if the store keeps any.</param>
/// <param name="HeroPath">Wide art on disk, if any.</param>
/// <param name="LastPlayed">When the store says it was last played.</param>
/// <param name="Playtime">How long the store says it's been played in all.</param>
/// <param name="InstallDir">The folder it's installed in (a Mac app's bundle): a program running from there means the game is
/// being played (see <see cref="XStream.Core.Handheld.RunningGames"/>).</param>
/// <param name="AddedGame">Added by hand as a game (not an app): it's with the games.</param>
/// <param name="System">What an emulated game ran on ("Super Nintendo").</param>
public sealed record InstalledGame(
    string Id,
    string Title,
    LocalStore Store,
    LocalLaunch Launch,
    string? ArtPath = null,
    string? HeroPath = null,
    DateTimeOffset? LastPlayed = null,
    TimeSpan? Playtime = null,
    string? InstallDir = null,
    string? System = null,
    bool AddedGame = false);

/// <summary>Where to look. <see cref="ForThisComputer"/> gives the real places; tests point each at a temporary folder.</summary>
public sealed record LocalPaths(
    IReadOnlyList<string> SteamRoots,
    IReadOnlyList<string> EpicManifestDirs,
    IReadOnlyList<string> HeroicDirs,
    IReadOnlyList<string> DesktopEntryDirs,
    bool Gog,
    bool MacApps,
    string ArtCache,
    IReadOnlyList<string>? XboxRoots = null)
{
    internal static bool InFlatpak => OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("FLATPAK_ID") is { Length: > 0 };

    public static LocalPaths ForThisComputer()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var epic = new List<string>();
        var heroic = new List<string>();
        var desktop = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            epic.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests"));
            heroic.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "heroic"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            epic.Add(Path.Combine(home, "Library", "Application Support", "Epic", "EpicGamesLauncher", "Data", "Manifests"));
            heroic.Add(Path.Combine(home, "Library", "Application Support", "heroic"));
        }
        else
        {
            // Inside Vexel's Flatpak, XDG_CONFIG_HOME is the sandbox's own folder: Heroic's is in the real one.
            var config = !InFlatpak && Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c ? c : Path.Combine(home, ".config");
            heroic.Add(Path.Combine(config, "heroic"));
            heroic.Add(Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", "config", "heroic"));
            desktop.AddRange(LinuxDesktopEntries.Dirs(home));
        }
        return new LocalPaths(Steam.SteamShortcuts.SteamRoots(), epic, heroic, desktop, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(),
            Path.Combine(Config.AppPaths.Root, "local-art"), XboxAppLibrary.Roots());
    }
}

/// <summary>
/// The games installed on this computer, from every store Vexel can read: Steam (Windows, Mac, Linux, the Deck), the Xbox
/// app, Ubisoft Connect, Amazon Games, the EA app and Battle.net (Windows), Epic
/// (Windows, Mac), GOG (Windows), Heroic (Epic, GOG and Amazon games on Linux, the Deck, Mac and Windows), games in
/// /Applications on a Mac, and games in the application menu on Linux. Only reads the stores' own files; never writes.
/// The same game from two places (Epic, and Epic through Heroic) is listed once, from the first store in that order.
/// </summary>
public static class InstalledGames
{
    public static IReadOnlyList<InstalledGame> Scan(LocalPaths? paths = null, Action<string>? log = null)
    {
        paths ??= LocalPaths.ForThisComputer();
        var all = new List<InstalledGame>();
        void Add(string what, Func<IEnumerable<InstalledGame>> scan)
        {
            try { all.AddRange(scan()); }
            catch (Exception e) { log?.Invoke($"Local games: couldn't read {what}: {e.Message}"); }
        }
        Add("Steam", () => SteamLibrary.Scan(paths.SteamRoots));
        Add("Epic", () => EpicLibrary.Scan(paths.EpicManifestDirs));
        if (paths.XboxRoots is { Count: > 0 } xbox) Add("the Xbox app", () => XboxAppLibrary.Scan(xbox));
        if (paths.Gog) Add("GOG", GogLibrary.Scan);
        // Windows: Ubisoft Connect, the EA app and Battle.net (from Windows' installed programs).
        if (paths.Gog) Add("Ubisoft Connect, Amazon Games, the EA app and Battle.net", WindowsLaunchers.Scan);
        Add("Heroic", () => HeroicLibrary.Scan(paths.HeroicDirs));
        if (paths.MacApps) Add("Applications", () => MacApps.Scan(paths.ArtCache));
        Add("the application menu", () => LinuxDesktopEntries.Scan(paths.DesktopEntryDirs));
        return Dedupe(all);
    }

    /// <summary>One entry per game: the first by id, then the first by name (the stores are scanned in order of preference).</summary>
    public static IReadOnlyList<InstalledGame> Dedupe(IEnumerable<InstalledGame> games)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<InstalledGame>();
        foreach (var g in games)
        {
            if (string.IsNullOrWhiteSpace(g.Title) || !ids.Add(g.Id)) continue;
            if (!names.Add(GameLibrary.NameKey(g.Title))) continue;
            list.Add(g);
        }
        return list.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static string StoreName(LocalStore s) => s switch
    {
        LocalStore.Steam => "Steam",
        LocalStore.Epic => "Epic Games",
        LocalStore.Gog => "GOG",
        LocalStore.Heroic => "Heroic",
        LocalStore.Xbox => "Xbox app",
        LocalStore.Ubisoft => "Ubisoft Connect",
        LocalStore.Ea => "EA app",
        LocalStore.BattleNet => "Battle.net",
        LocalStore.Amazon => "Amazon Games",
        LocalStore.Emulator => "Emulator",
        _ => "App",
    };

    /// <summary>
    /// Starts a game. Inside Vexel's Flatpak, programs and links go to the host through flatpak-spawn (the sandbox can't
    /// see the games or the stores otherwise).
    /// </summary>
    public static void Start(LocalLaunch launch)
    {
        bool flatpak = LocalPaths.InFlatpak;
        ProcessStartInfo psi;
        if (launch.Url is { } url)
        {
            if (flatpak) psi = new ProcessStartInfo("flatpak-spawn", ["--host", "xdg-open", url]);
            else if (OperatingSystem.IsLinux()) psi = new ProcessStartInfo("xdg-open", [url]);
            else if (OperatingSystem.IsMacOS()) psi = new ProcessStartInfo("/usr/bin/open", [url]);
            else psi = new ProcessStartInfo(url) { UseShellExecute = true };
        }
        else if (launch.File is { } file)
        {
            var args = launch.Args ?? [];
            if (flatpak)
            {
                var a = new List<string> { "--host" };
                if (launch.WorkDir is { } wd) a.Add("--directory=" + wd);
                a.Add(file);
                a.AddRange(args);
                psi = new ProcessStartInfo("flatpak-spawn", a);
            }
            else if (launch.Shell)
                psi = new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = launch.WorkDir ?? Path.GetDirectoryName(file) ?? "" };
            else
            {
                psi = new ProcessStartInfo(file, args);
                if (launch.WorkDir is { } wd && Directory.Exists(wd)) psi.WorkingDirectory = wd;
            }
        }
        else throw new InvalidOperationException("Nothing to start");
        if (!psi.UseShellExecute) psi.CreateNoWindow = launch.Url is not null;
        using var p = Process.Start(psi);
    }

    internal static DateTimeOffset? FromUnix(long? seconds) =>
        seconds is > 0 and < 32503680000 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).ToLocalTime() : null;
}
