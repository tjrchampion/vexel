using System.Diagnostics;
using XStream.Core.Handheld;

namespace XStream.Core.Boost;

/// <summary>A program of yours using a lot right now: its name, its processes, memory (GB) and processor use (%).</summary>
public sealed record HeavyApp(string Name, IReadOnlyList<int> Pids, double MemoryGb, double CpuPercent, string? MacBundle = null)
{
    public string Usage => string.Join(", ", new[]
    {
        MemoryGb >= 0.1 ? $"{MemoryGb:0.0} GB" : "",
        CpuPercent >= 8 ? $"{CpuPercent:0}% processor" : "",
    }.Where(x => x.Length > 0));
}

/// <summary>
/// Your programs using a lot of memory or processor right now, for the "Ready to play" panel to offer closing, one at a
/// time, when you press it. Never closed by themselves (unlike the boost's fixed list, an unknown program may have
/// unsaved work). Only your own programs; never the system's, the game's, Vexel's, launchers, chat or the handheld's
/// own software.
/// </summary>
public static class HeavyApps
{
    private const double MemoryGb = 0.4, Cpu = 8;

    /// <summary>Never offered: the system's own, launchers, chat and music, the handhelds' software, Vexel.</summary>
    private static readonly HashSet<string> Keep = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        "explorer", "dwm", "csrss", "winlogon", "svchost", "sihost", "ctfmon", "RuntimeBroker", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "SearchApp", "TextInputHost", "audiodg", "fontdrvhost", "conhost", "Taskmgr", "smartscreen", "SecurityHealthSystray",
        "MsMpEng", "dllhost", "taskhostw", "LockApp", "ApplicationFrameHost", "SystemSettings", "GameBar", "GameBarFTServer", "XboxPcApp",
        "ArmouryCrate", "ArmouryCrateSE", "ArmourySocketServer", "ArmouryCrate.UserSessionHelper", "LegionSpace", "LegionGoQuickSettings", "MSI Center M",
        "HandheldCompanion", "steamwebhelper", "EpicWebHelper", "GalaxyClient Helper",
        // Mac
        "Finder", "Dock", "SystemUIServer", "loginwindow", "ControlCenter", "NotificationCenter", "WindowManager", "Spotlight", "coreaudiod",
        // Linux
        "gamescope", "Xwayland", "plasmashell", "gnome-shell", "kwin_wayland", "kwin_x11", "pipewire", "pipewire-pulse", "wireplumber", "pulseaudio",
        "systemd", "dbus-daemon", "dbus-broker", "xdg-desktop-portal", "ibus-daemon", "maliit-server", "hhd", "inputplumber", "powerstation",
        // Everywhere
        "steam", "Steam", "EpicGamesLauncher", "Epic Games Launcher", "GalaxyClient", "GOG Galaxy", "heroic", "Heroic", "Discord", "Spotify",
        "Vexel", "XStream", "xstream", "dotnet", "Sunshine", "sunshine", "Moonlight", "chiaki", "chiaki-ng", "Playnite.FullscreenApp", "Playnite.DesktopApp",
    };

    /// <summary>The heavy ones now, heaviest first (up to six). Takes about a second (processor use needs two readings).</summary>
    public static IReadOnlyList<HeavyApp> Find(IEnumerable<int>? skipPids = null)
    {
        var skip = new HashSet<int>(skipPids ?? []) { Environment.ProcessId };
        try { skip.Add(Process.GetCurrentProcess().Id); } catch { }
        var all = OperatingSystem.IsWindows() ? Windows(skip) : Unix(skip);
        return all.Where(a => a.MemoryGb >= MemoryGb || a.CpuPercent >= Cpu)
            .Where(a => !Keep.Contains(a.Name) && !GameBoost.WindowsApps.Concat(GameBoost.MacApps).Concat(GameBoost.LinuxApps).Any(b => b.Name == a.Name))
            .OrderByDescending(a => a.MemoryGb + a.CpuPercent / 20).Take(6).ToList();
    }

    private static List<HeavyApp> Windows(HashSet<int> skip)
    {
        int session;
        try { session = Process.GetCurrentProcess().SessionId; } catch { session = -1; }
        var first = new Dictionary<int, (string Name, TimeSpan Cpu, long Mem)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (skip.Contains(p.Id) || p.SessionId != session || p.SessionId == 0) continue;
                    first[p.Id] = (p.ProcessName, p.TotalProcessorTime, p.PrivateMemorySize64);
                }
                catch { /* protected (anti-cheat, system): not ours to close */ }
            }
        }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(1000);
        double secs = sw.Elapsed.TotalSeconds * Environment.ProcessorCount;
        var byName = new Dictionary<string, (List<int> Pids, double Mem, double Cpu)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, (name, cpu0, mem)) in first)
        {
            double cpu = 0;
            try { using var p = Process.GetProcessById(pid); cpu = (p.TotalProcessorTime - cpu0).TotalSeconds / secs * 100; } catch { continue; }
            if (!byName.TryGetValue(name, out var e)) e = ([], 0, 0);
            e.Pids.Add(pid);
            byName[name] = (e.Pids, e.Mem + mem / 1e9, e.Cpu + cpu);
        }
        return byName.Select(kv => new HeavyApp(kv.Key, kv.Value.Pids, kv.Value.Mem, kv.Value.Cpu)).ToList();
    }

    private static List<HeavyApp> Unix(HashSet<int> skip)
    {
        // Your own processes: memory (resident, KB), processor (%), program.
        var r = OperatingSystem.IsMacOS()
            ? HostShell.Run("ps", ["-x", "-o", "pid=,rss=,%cpu=,comm="], 5000)
            : HostShell.Run("ps", ["-u", Environment.UserName, "-o", "pid=,rss=,pcpu=,args="], 5000);
        if (r is not { Code: 0 } x) return [];
        int parent = 0;
        try { parent = ParentOf(Environment.ProcessId); } catch { }
        var byName = new Dictionary<string, (List<int> Pids, double Mem, double Cpu, string? Bundle)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in x.Output.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || !int.TryParse(parts[0], out int pid) || skip.Contains(pid) || pid == parent) continue;
            if (!long.TryParse(parts[1], out long kb)) continue;
            double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double cpu);
            string prog = parts[3];
            if (prog.StartsWith("/System/", StringComparison.Ordinal) || prog.StartsWith("/usr/libexec/", StringComparison.Ordinal)
                || prog.StartsWith("/usr/sbin/", StringComparison.Ordinal) || prog.StartsWith("/sbin/", StringComparison.Ordinal)) continue;
            string? bundle = null;
            string name;
            int app = prog.IndexOf(".app/", StringComparison.OrdinalIgnoreCase);
            if (OperatingSystem.IsMacOS() && app > 0)
            {
                bundle = prog[..(app + 4)];
                name = Path.GetFileNameWithoutExtension(bundle);
            }
            else name = Path.GetFileName(OperatingSystem.IsLinux() ? prog.Split(' ')[0] : prog);
            if (name.Length == 0) continue;
            if (!byName.TryGetValue(name, out var e)) e = ([], 0, 0, bundle);
            e.Pids.Add(pid);
            byName[name] = (e.Pids, e.Mem + kb * 1024 / 1e9, e.Cpu + cpu, e.Bundle ?? bundle);
        }
        return byName.Select(kv => new HeavyApp(kv.Key, kv.Value.Pids, kv.Value.Mem, kv.Value.Cpu, kv.Value.Bundle)).ToList();
    }

    private static int ParentOf(int pid)
    {
        var r = HostShell.Run("ps", ["-o", "ppid=", "-p", pid.ToString()], 3000);
        return r is { Code: 0 } x && int.TryParse(x.Output.Trim(), out int pp) ? pp : 0;
    }

    /// <summary>Closes it the polite way first (its windows close, so it can save), then makes sure.</summary>
    public static void Close(HeavyApp app)
    {
        if (app.MacBundle is { } bundle)
        {
            HostShell.Run("osascript", ["-e", $"quit app \"{Path.GetFileNameWithoutExtension(bundle).Replace("\"", "")}\""], 10_000);
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (var pid in app.Pids)
                try { using var p = Process.GetProcessById(pid); p.CloseMainWindow(); } catch { }
            Thread.Sleep(2500);
            foreach (var pid in app.Pids)
                try { using var p = Process.GetProcessById(pid); if (!p.HasExited) p.Kill(); } catch { }
            return;
        }
        foreach (var pid in app.Pids) HostShell.Run("kill", [pid.ToString()], 3000); // SIGTERM: programs save and quit
    }
}
