using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using XStream.Core.Handheld;

namespace XStream.Core.Boost;

/// <summary>What the gaming boost does (~/.xstream/boost.json). Couch mode applies it; leaving puts everything back.</summary>
public sealed record BoostOptions
{
    public bool Enabled { get; init; } = true;
    public bool CloseApps { get; init; } = true;
    /// <summary>Background apps you chose to keep running (by name: "OneDrive").</summary>
    public List<string> KeepRunning { get; init; } = [];
    public bool QuietNotifications { get; init; } = true;
    public bool Performance { get; init; } = true;
    /// <summary>Windows: pause Search indexing, SysMain, Windows Update and friends (asks for admin permission).</summary>
    public bool PauseServices { get; init; }

    private static string File_ => Path.Combine(Config.AppPaths.Root, "boost.json");
    public static BoostOptions Load()
    {
        try { if (File.Exists(File_) && JsonSerializer.Deserialize<BoostOptions>(File.ReadAllText(File_)) is { } o) return o; } catch { }
        return new BoostOptions();
    }
    public void Save()
    {
        try { Directory.CreateDirectory(Config.AppPaths.Root); File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A background app the boost can close: its name, the process names it runs as, and how to start it again.</summary>
public sealed record BackgroundApp(string Name, string[] Processes, string[]? RestartArgs = null, bool Restart = true, string? GracefulArg = null);

/// <summary>One line of the boost's report: what it did (or couldn't).</summary>
public sealed record BoostStep(string Title, string Detail, bool Done);

/// <summary>Everything the boost changed, to put back (saved to disk, so a crash still gets restored next start).</summary>
public sealed class BoostState
{
    public List<ClosedApp> Closed { get; set; } = [];
    public int? ToastsWere { get; set; }
    public int? GameModeWas { get; set; }
    public Guid? PowerModeWas { get; set; }
    public string? LinuxProfileWas { get; set; }
    public bool? GnomeBannersWere { get; set; }
    public bool BalooSuspended { get; set; }
    public List<string> StoppedServices { get; set; } = [];
}

public sealed record ClosedApp(string Name, string Path, string[]? Args);

/// <summary>
/// The gaming boost: when couch mode starts, everything that isn't the game steps aside, and comes back when you leave.
/// Only things it knows are safe to stop and start again: background sync and chat apps (OneDrive, Teams, Dropbox,
/// Widgets…; never launchers, Discord, audio or the handheld's own software), notifications, the power mode, and on
/// Windows, if you allow it, a few background services (Search indexing, SysMain, Windows Update, Delivery
/// Optimization, telemetry). Windows: all of it. Linux: apps, the power profile, GNOME banners, KDE's file indexer.
/// Mac: apps (macOS's own Game Mode starts by itself in full screen; Focus can't be switched by apps).
/// </summary>
public static class GameBoost
{
    private static string StateFile => Path.Combine(Config.AppPaths.Root, "boost-state.json");

    public static readonly BackgroundApp[] WindowsApps =
    [
        new("OneDrive", ["OneDrive"], ["/background"], GracefulArg: "/shutdown"),
        new("Microsoft Teams", ["ms-teams", "Teams"], ["--system-initiated"]),
        new("Widgets", ["Widgets", "WidgetService"], Restart: false),
        new("Phone Link", ["PhoneExperienceHost", "YourPhone"], Restart: false),
        new("Copilot", ["Copilot", "M365Copilot"], Restart: false),
        new("Cortana", ["Cortana"], Restart: false),
        new("Microsoft Photos", ["Microsoft.Photos", "PhotosService"], Restart: false),
        new("Skype", ["Skype"]),
        new("Dropbox", ["Dropbox"], ["/home"]),
        new("Google Drive", ["GoogleDriveFS"]),
        new("iCloud", ["iCloudServices", "iCloudDrive", "iCloudPhotos", "iCloudHome"]),
        new("Adobe Creative Cloud", ["Creative Cloud", "CCXProcess", "CCLibrary", "Adobe Desktop Service", "AdobeIPCBroker"]),
        new("Slack", ["slack"], ["--startup"]),
        new("Zoom", ["Zoom"], Restart: false),
    ];

    public static readonly BackgroundApp[] MacApps =
    [
        new("Microsoft Teams", ["Microsoft Teams.app", "Microsoft Teams (work or school).app", "Microsoft Teams classic.app"]),
        new("OneDrive", ["OneDrive.app"]),
        new("Dropbox", ["Dropbox.app"]),
        new("Google Drive", ["Google Drive.app"]),
        new("Adobe Creative Cloud", ["Creative Cloud.app", "Adobe Creative Cloud.app"]),
        new("Slack", ["Slack.app"]),
        new("Zoom", ["zoom.us.app"], Restart: false),
        new("Skype", ["Skype.app"]),
    ];

    public static readonly BackgroundApp[] LinuxApps =
    [
        new("Dropbox", ["dropbox"]),
        new("OneDrive", ["onedrive", "onedrivegui"]),
        new("Microsoft Teams", ["teams-for-linux", "teams"]),
        new("Slack", ["slack"]),
        new("Zoom", ["zoom"], Restart: false),
        new("Insync", ["insync"]),
        new("Nextcloud", ["nextcloud"]),
        new("MEGA", ["megasync"]),
    ];

    /// <summary>Windows services the boost may pause (with permission). Only these; anything else is refused.</summary>
    public static readonly (string Name, string Title)[] Services =
    [
        ("WSearch", "Windows Search indexing"),
        ("SysMain", "SysMain (Superfetch)"),
        ("wuauserv", "Windows Update"),
        ("DoSvc", "Delivery Optimization"),
        ("DiagTrack", "Telemetry"),
    ];

    /// <summary>The background apps running now that the boost could close, with their processes.</summary>
    public static IReadOnlyList<(BackgroundApp App, List<(int Pid, string Path)> Procs)> Running(IEnumerable<(int Pid, string Path)>? procs = null)
    {
        var list = (procs ?? RunningGames.Processes()).ToList();
        var catalogue = OperatingSystem.IsWindows() ? WindowsApps : OperatingSystem.IsMacOS() ? MacApps : LinuxApps;
        var found = new List<(BackgroundApp, List<(int, string)>)>();
        foreach (var app in catalogue)
        {
            var mine = list.Where(p => Is(app, p.Path)).ToList();
            if (mine.Count > 0) found.Add((app, mine));
        }
        return found;
    }

    /// <summary>Does this program belong to the app? Mac: inside its bundle; elsewhere: the program's own file name.</summary>
    public static bool Is(BackgroundApp app, string path)
    {
        if (OperatingSystem.IsMacOS() || app.Processes.Any(p => p.EndsWith(".app", StringComparison.Ordinal)))
            return app.Processes.Any(b => path.Contains("/" + b + "/", StringComparison.OrdinalIgnoreCase));
        // Linux lists command lines ("program --flag"); Windows gives the program alone (often with spaces in it).
        string first = OperatingSystem.IsLinux() ? path.Split(' ')[0] : path;
        string name = Path.GetFileNameWithoutExtension(first.Replace('\\', '/').Split('/')[^1]);
        return app.Processes.Any(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Applies the boost. Returns what it changed (also saved to disk) and a report for the screen.</summary>
    public static async Task<(BoostState State, List<BoostStep> Steps)> ApplyAsync(BoostOptions o, Action<string>? log = null)
    {
        var state = new BoostState();
        var steps = new List<BoostStep>();
        void Step(string title, string detail, bool done) { steps.Add(new BoostStep(title, detail, done)); log?.Invoke($"Boost: {title}: {detail}"); }

        if (o.CloseApps)
        {
            var closed = new List<string>();
            foreach (var (app, procs) in Running())
            {
                if (o.KeepRunning.Contains(app.Name, StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    string path = MainProgram(app, procs);
                    await Task.Run(() => Close(app, procs, path));
                    if (app.Restart) state.Closed.Add(new ClosedApp(app.Name, path, app.RestartArgs));
                    closed.Add(app.Name);
                }
                catch (Exception e) { log?.Invoke($"Boost: couldn't close {app.Name}: {e.Message}"); }
            }
            Step("Background apps", closed.Count > 0 ? "Closed " + string.Join(", ", closed) : "Nothing to close", true);
            Save(state);
        }

        if (OperatingSystem.IsWindows())
        {
            if (o.QuietNotifications)
            {
                state.ToastsWere = RegGet(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled") ?? 1;
                RegSet(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", 0);
                Step("Notifications", "Off until you leave couch mode", true);
            }
            state.GameModeWas = RegGet(@"Software\Microsoft\GameBar", "AutoGameModeEnabled");
            RegSet(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
            Step("Windows Game Mode", "On", true);
            if (o.Performance)
            {
                if (!PluggedIn() && HandheldDevice.Current is not null)
                    Step("Power mode", "Left as it is on battery (the quick menu's power limit decides)", false);
                else
                    try
                    {
                        if (PowerGetEffectiveOverlayScheme(out var was) == 0) state.PowerModeWas = was;
                        bool ok = PowerSetActiveOverlayScheme(BestPerformance) == 0;
                        Step("Power mode", ok ? "Best performance" : "Windows refused", ok);
                    }
                    catch (EntryPointNotFoundException) { Step("Power mode", "Not on this Windows", false); }
            }
            if (o.PauseServices) steps.Add(await PauseServicesAsync(state, log));
        }
        else if (OperatingSystem.IsLinux())
        {
            if (o.Performance && HostShell.Run("powerprofilesctl", ["get"], 3000) is { Code: 0 } pp)
            {
                if (!PluggedIn() && HandheldDevice.Current is not null) Step("Power profile", "Left as it is on battery", false);
                else
                {
                    state.LinuxProfileWas = pp.Output.Trim();
                    bool ok = HostShell.Run("powerprofilesctl", ["set", "performance"], 5000) is { Code: 0 };
                    Step("Power profile", ok ? "Performance" : "This computer has no performance profile", ok);
                    if (!ok) state.LinuxProfileWas = null;
                }
            }
            if (o.QuietNotifications && HostShell.Run("gsettings", ["get", "org.gnome.desktop.notifications", "show-banners"], 3000) is { Code: 0 } g)
            {
                state.GnomeBannersWere = g.Output.Trim() == "true";
                HostShell.Run("gsettings", ["set", "org.gnome.desktop.notifications", "show-banners", "false"], 3000);
                Step("Notifications", "Banners off until you leave couch mode", true);
            }
            if (HostShell.Run("balooctl", ["suspend"], 3000) is { Code: 0 })
            {
                state.BalooSuspended = true;
                Step("File indexing", "Paused", true);
            }
        }
        else if (OperatingSystem.IsMacOS())
            Step("Game Mode", "macOS turns it on by itself while Vexel is full screen", true);

        Save(state);
        return (state, steps);
    }

    /// <summary>Windows: pauses the background services that are running (one admin prompt per Vexel run), into the state.</summary>
    public static async Task<BoostStep> PauseServicesAsync(BoostState state, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return new BoostStep("Background services", "Windows only", false);
        var running = await Task.Run(() => Services.Where(s => ServiceRunning(s.Name)).ToList());
        if (running.Count > 0 && !ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } err)
            return new BoostStep("Background services", err, false);
        foreach (var (name, _) in running)
            if (await ElevatedHelper.SendAsync("service-stop " + name) is null && !state.StoppedServices.Contains(name)) state.StoppedServices.Add(name);
        Save(state);
        var step = new BoostStep("Background services", state.StoppedServices.Count > 0
            ? "Paused " + string.Join(", ", Services.Where(s => state.StoppedServices.Contains(s.Name)).Select(s => s.Title))
            : "Nothing to pause", true);
        log?.Invoke($"Boost: {step.Title}: {step.Detail}");
        return step;
    }

    /// <summary>Starts one closed app again now (you chose to keep it running), and forgets it in the state.</summary>
    public static void Keep(BoostState state, string name)
    {
        foreach (var app in state.Closed.Where(a => a.Name == name).ToList())
        {
            try { StartAgain(app); } catch { }
            state.Closed.Remove(app);
        }
        Save(state);
    }

    /// <summary>Puts back everything the boost changed. Safe to call twice; the saved state is removed after.</summary>
    public static async Task RestoreAsync(BoostState? state, Action<string>? log = null)
    {
        state ??= LoadState();
        if (state is null) return;
        if (OperatingSystem.IsWindows())
        {
            if (state.ToastsWere is { } t) RegSet(@"Software\Microsoft\Windows\CurrentVersion\PushNotifications", "ToastEnabled", t);
            if (state.GameModeWas is { } gm) RegSet(@"Software\Microsoft\GameBar", "AutoGameModeEnabled", gm);
            if (state.PowerModeWas is { } pm) try { PowerSetActiveOverlayScheme(pm); } catch { }
            if (state.StoppedServices.Count > 0)
            {
                if (ElevatedHelper.Running || await ElevatedHelper.StartAsync() is null)
                    foreach (var s in state.StoppedServices) await ElevatedHelper.SendAsync("service-start " + s);
            }
        }
        if (state.LinuxProfileWas is { Length: > 0 } lp) HostShell.Run("powerprofilesctl", ["set", lp], 5000);
        if (state.GnomeBannersWere is { } gb) HostShell.Run("gsettings", ["set", "org.gnome.desktop.notifications", "show-banners", gb ? "true" : "false"], 3000);
        if (state.BalooSuspended) HostShell.Run("balooctl", ["resume"], 3000);
        foreach (var app in state.Closed)
        {
            try { StartAgain(app); log?.Invoke("Boost: started " + app.Name + " again"); }
            catch (Exception e) { log?.Invoke($"Boost: couldn't start {app.Name} again: {e.Message}"); }
        }
        try { File.Delete(StateFile); } catch { }
    }

    /// <summary>A boost left over from a crash (or a forced quit) is put back when Vexel starts.</summary>
    public static Task RestoreLeftoverAsync(Action<string>? log = null) => File.Exists(StateFile) ? RestoreAsync(null, log) : Task.CompletedTask;

    private static string MainProgram(BackgroundApp app, List<(int Pid, string Path)> procs)
    {
        if (OperatingSystem.IsMacOS())
        {
            var p = procs[0].Path;
            int i = p.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? p[..(i + 4)] : p;
        }
        // The process named first in the list (OneDrive.exe, not a helper).
        foreach (var name in app.Processes)
            foreach (var (_, path) in procs)
                if (Is(app with { Processes = [name] }, path)) return Program(path);
        return Program(procs[0].Path);
        static string Program(string p) => OperatingSystem.IsLinux() ? p.Split(' ')[0] : p;
    }

    private static void Close(BackgroundApp app, List<(int Pid, string Path)> procs, string main)
    {
        if (OperatingSystem.IsMacOS())
        {
            string name = Path.GetFileNameWithoutExtension(main);
            HostShell.Run("osascript", ["-e", $"quit app \"{name.Replace("\"", "")}\""], 8000);
            return;
        }
        if (app.GracefulArg is { } g && OperatingSystem.IsWindows())
        {
            try { using var p = Process.Start(new ProcessStartInfo(main, [g]) { UseShellExecute = false, CreateNoWindow = true }); p?.WaitForExit(8000); } catch { }
            Thread.Sleep(500);
        }
        foreach (var (pid, _) in procs)
        {
            if (Local.LocalPaths.InFlatpak) { HostShell.Run("kill", [pid.ToString()], 3000); continue; }
            try { using var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static void StartAgain(ClosedApp app)
    {
        if (OperatingSystem.IsMacOS()) { HostShell.Run("/usr/bin/open", ["-g", app.Path], 8000); return; }
        if (Local.LocalPaths.InFlatpak) { HostShell.Run("sh", ["-c", "setsid \"$0\" \"$@\" >/dev/null 2>&1 &", app.Path, .. app.Args ?? []], 5000); return; }
        var psi = new ProcessStartInfo(app.Path, app.Args ?? []) { UseShellExecute = OperatingSystem.IsWindows(), WorkingDirectory = Path.GetDirectoryName(app.Path) ?? "" };
        Process.Start(psi)?.Dispose();
    }

    private static void Save(BoostState s)
    {
        try { Directory.CreateDirectory(Config.AppPaths.Root); File.WriteAllText(StateFile, JsonSerializer.Serialize(s)); } catch { }
    }

    private static BoostState? LoadState()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<BoostState>(File.ReadAllText(StateFile)) : null; } catch { return null; }
    }

    // ---- The system check shown with the boost ----------------------------------------------------------------

    /// <summary>Free memory in GB (null: unknown) and whether it's plugged in.</summary>
    public static (double? FreeGb, double? TotalGb, bool PluggedIn, int? BatteryPercent) Check()
    {
        double? free = null, total = null;
        int? battery = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var m = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref m)) { free = m.AvailPhys / 1e9; total = m.TotalPhys / 1e9; }
                if (GetSystemPowerStatus(out var ps) && ps.BatteryLifePercent <= 100) battery = ps.BatteryLifePercent;
            }
            else if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemAvailable:")) free = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024 / 1e9;
                    if (line.StartsWith("MemTotal:")) total = long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) * 1024 / 1e9;
                }
                var cap = HostShell.Glob("/sys/class/power_supply/BAT*/capacity").FirstOrDefault();
                if (cap is not null && int.TryParse(HostShell.Read(cap), out int b)) battery = b;
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (HostShell.Run("sysctl", ["-n", "hw.memsize"], 3000) is { Code: 0 } t && long.TryParse(t.Output, out long bytes)) total = bytes / 1e9;
                if (HostShell.Run("pmset", ["-g", "batt"], 3000) is { Code: 0 } p && System.Text.RegularExpressions.Regex.Match(p.Output, @"(\d+)%") is { Success: true } mm)
                    battery = int.Parse(mm.Groups[1].Value);
            }
        }
        catch { }
        return (free, total, PluggedIn(), battery);
    }

    public static bool PluggedIn()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return !GetSystemPowerStatus(out var s) || s.ACLineStatus != 0;
            if (OperatingSystem.IsLinux())
            {
                var online = HostShell.Glob("/sys/class/power_supply/*/online").Select(HostShell.Read).ToList();
                return online.Count == 0 || online.Contains("1");
            }
            if (OperatingSystem.IsMacOS()) return HostShell.Run("pmset", ["-g", "batt"], 3000)?.Output.Contains("AC Power") ?? true;
        }
        catch { }
        return true;
    }

    // ---- Windows bits -------------------------------------------------------------------------------------------

    private static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");

    public static bool ServiceRunning(string name) =>
        OperatingSystem.IsWindows() && HostShell.Run("sc.exe", ["query", name], 5000) is { Code: 0 } r && r.Output.Contains("RUNNING");

    private static int? RegGet(string key, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name) is int v ? v : null;
    }

    private static void RegSet(string key, string name, int value)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key);
            k.SetValue(name, value, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch { }
    }

    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid scheme);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended; }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int LifeTime, FullLifeTime; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus s);
}
