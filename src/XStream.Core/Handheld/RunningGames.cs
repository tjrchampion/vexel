using System.Diagnostics;
using System.Runtime.InteropServices;
using XStream.Core.Local;

namespace XStream.Core.Handheld;

/// <summary>An installed game that's running now, and its process (to bring it back to the front), when known.</summary>
public sealed record RunningGame(InstalledGame Game, int? ProcessId, string? Program);

/// <summary>
/// Which installed game is being played: the one Steam says is running (its RunningAppID, also right for Proton
/// games), else one with a program running from its install folder (Epic, GOG, Heroic, Mac apps). Only reads the
/// process list; works whether or not Vexel started the game.
/// </summary>
public static class RunningGames
{
    public static RunningGame? Find(IReadOnlyList<InstalledGame> games, Action<string>? log = null)
    {
        try
        {
            if (SteamRunningAppId() is { } id && games.FirstOrDefault(g => g.Id == "steam:" + id) is { } steam)
            {
                var proc = steam.InstallDir is not null ? Match([steam], Processes()) : null;
                return new RunningGame(steam, proc?.ProcessId, proc?.Program);
            }
            var withDirs = games.Where(g => g.InstallDir is { Length: > 3 }).ToList();
            return withDirs.Count == 0 ? null : Match(withDirs, Processes());
        }
        catch (Exception e) { log?.Invoke("Running games: " + e.Message); return null; }
    }

    /// <summary>
    /// Everything of yours that's running: the installed games (as <see cref="Find"/>), then the apps you added to Home
    /// (Discord, Spotify…), matched by their bundle (Mac), their program (Linux desktop entry) or their name (a Windows
    /// shortcut doesn't say which program it starts: "Discord" is Discord.exe, "Google Chrome" is chrome.exe).
    /// </summary>
    public static IReadOnlyList<RunningGame> All(IReadOnlyList<InstalledGame> games, IReadOnlyList<InstalledGame> apps, Action<string>? log = null)
    {
        var list = new List<RunningGame>();
        try
        {
            var procs = Processes().ToList();
            if (SteamRunningAppId() is { } id && games.FirstOrDefault(g => g.Id == "steam:" + id) is { } steam)
            {
                var proc = steam.InstallDir is not null ? Match([steam], procs) : null;
                list.Add(new RunningGame(steam, proc?.ProcessId, proc?.Program));
            }
            foreach (var g in games.Where(g => g.InstallDir is { Length: > 3 } && list.All(r => r.Game.Id != g.Id)))
                if (Match([g], procs) is { } r) list.Add(r);
            foreach (var a in apps)
                if (MatchApp(a, procs) is { } r) list.Add(r);
        }
        catch (Exception e) { log?.Invoke("Running apps: " + e.Message); }
        return list;
    }

    /// <summary>An added app's running process, if any. Public for tests.</summary>
    public static RunningGame? MatchApp(InstalledGame app, IReadOnlyList<(int Pid, string Path)> procs)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        // A Mac app: anything running from inside its bundle.
        if (app.Launch.Args is [var bundle] && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var r = Match([app with { InstallDir = bundle }], procs);
            return r is null ? null : r with { Game = app };
        }
        // A program run directly (Linux desktop entry, an AppImage, an .exe picked by hand): that program.
        if (app.Launch.File is { } file && !app.Launch.Shell && !file.EndsWith("/sh", StringComparison.Ordinal) && Path.IsPathFullyQualified(file))
            foreach (var (pid, path) in procs)
                if (string.Equals(Normalise(path), Normalise(file), cmp)) return new RunningGame(app, pid, path);
        // By name: the program's file name is the app's name, or one of its words ("Google Chrome": chrome).
        string Squash(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        string title = Squash(app.Title);
        var words = app.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Squash).Where(w => w.Length >= 4).ToHashSet();
        string? exeName = app.Launch.File is { } f && f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Squash(Path.GetFileNameWithoutExtension(f)) : null;
        foreach (var (pid, path) in procs)
        {
            string name = Squash(Path.GetFileNameWithoutExtension(Normalise(path).Split(' ')[0]));
            if (name.Length < 3) continue;
            if (name == title || name == exeName || words.Contains(name)) return new RunningGame(app, pid, path);
        }
        return null;
    }

    /// <summary>The first game with a running program inside its install folder. Public for tests.</summary>
    public static RunningGame? Match(IReadOnlyList<InstalledGame> games, IEnumerable<(int Pid, string Path)> processes)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var dirs = games.Where(g => g.InstallDir is { Length: > 3 })
            .Select(g => (g, dir: g.InstallDir!.TrimEnd('/', '\\') + (g.InstallDir!.Contains('\\') ? "\\" : "/"))).ToList();
        foreach (var (pid, path) in processes)
        {
            string p = Normalise(path);
            foreach (var (g, dir) in dirs)
                if (p.StartsWith(Normalise(dir), cmp)) return new RunningGame(g, pid, path);
        }
        return null;
    }

    /// <summary>A Proton game's Windows path ("Z:\home\deck\…") as the Linux one; forward slashes everywhere.</summary>
    internal static string Normalise(string p)
    {
        if (p.Length > 2 && p[1] == ':' && (p[0] is 'Z' or 'z') && OperatingSystem.IsLinux()) p = p[2..];
        return p.Replace('\\', '/');
    }

    /// <summary>The Steam game running now (0 or missing: none).</summary>
    public static string? SteamRunningAppId()
    {
        if (OperatingSystem.IsWindows())
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return k?.GetValue("RunningAppID") is int v && v > 0 ? v.ToString() : null;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] files = OperatingSystem.IsMacOS()
            ? [Path.Combine(home, "Library", "Application Support", "Steam", "registry.vdf")]
            : [Path.Combine(home, ".steam", "registry.vdf"), Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".steam", "registry.vdf")];
        foreach (var f in files)
        {
            if (!File.Exists(f)) continue;
            var id = TextVdf.Load(f)?.Path("Registry", "HKCU", "Software", "Valve", "Steam")?.Long("RunningAppID");
            if (id is > 0) return id.Value.ToString();
        }
        return null;
    }

    /// <summary>Every process's program (and on Linux its command line, where a Proton game's path shows).</summary>
    public static IEnumerable<(int Pid, string Path)> Processes()
    {
        if (OperatingSystem.IsWindows()) return WindowsProcesses();
        if (OperatingSystem.IsMacOS()) return PsList("ps", ["-axo", "pid=,comm="]);
        if (LocalPaths.InFlatpak) return PsList("ps", ["-eo", "pid=,args="]);
        return LinuxProcesses();
    }

    private static IEnumerable<(int, string)> PsList(string ps, string[] args)
    {
        var r = HostShell.Run(ps, args, 5000);
        if (r is not { Code: 0 } x) yield break;
        foreach (var line in x.Output.Split('\n'))
        {
            var t = line.TrimStart();
            int sp = t.IndexOf(' ');
            if (sp > 0 && int.TryParse(t[..sp], out int pid)) yield return (pid, t[(sp + 1)..].Trim());
        }
    }

    private static IEnumerable<(int, string)> LinuxProcesses()
    {
        string[] dirs;
        try { dirs = Directory.GetDirectories("/proc"); } catch { yield break; }
        foreach (var d in dirs)
        {
            if (!int.TryParse(Path.GetFileName(d), out int pid)) continue;
            string? exe = null, cmd = null;
            try { exe = new FileInfo(Path.Combine(d, "exe")).LinkTarget; } catch { }
            try { cmd = File.ReadAllText(Path.Combine(d, "cmdline")).Replace('\0', ' ').Trim(); } catch { }
            if (exe is { Length: > 0 }) yield return (pid, exe);
            // Wine and Proton games: the program is wine's; the game's own path is an argument.
            if (cmd is { Length: > 0 })
                foreach (var arg in cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (arg.Contains('/') || arg.Contains('\\')) yield return (pid, arg);
        }
    }

    private static IEnumerable<(int, string)> WindowsProcesses()
    {
        foreach (var p in Process.GetProcesses())
        {
            string? path = null;
            int id = 0;
            try
            {
                id = p.Id;
                var h = OpenProcess(0x1000, false, id); // PROCESS_QUERY_LIMITED_INFORMATION
                if (h != IntPtr.Zero)
                {
                    var buf = new char[1024];
                    int size = buf.Length;
                    if (QueryFullProcessImageName(h, 0, buf, ref size)) path = new string(buf, 0, size);
                    CloseHandle(h);
                }
            }
            catch { }
            finally { p.Dispose(); }
            if (path is not null) yield return (id, path);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr h, uint flags, char[] name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
}
