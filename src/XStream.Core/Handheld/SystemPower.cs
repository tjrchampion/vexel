using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace XStream.Core.Handheld;

/// <summary>
/// The computer's own power buttons, for the quick menu: sleep, lock, sign out, restart and shut down, on Windows,
/// macOS and Linux (the Steam Deck too, from Game Mode or the desktop). Plus the battery and whether it's charging, for
/// the menu's header. Each action returns null when it was started, else why not.
/// </summary>
public static partial class SystemPower
{
    public enum Kind { Sleep, Lock, SignOut, Restart, ShutDown }

    public static bool Has(Kind k) => k switch
    {
        // Linux: signing out ends this login session, so it needs to know which one (logind gives every session one).
        Kind.SignOut => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            || (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_SESSION_ID") is { Length: > 0 }),
        _ => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(),
    };

    /// <summary>What signing out is called here.</summary>
    public static string SignOutName => OperatingSystem.IsWindows() ? "Sign out" : "Log out";

    public static string? Do(Kind k)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows(k);
            if (OperatingSystem.IsMacOS()) return Mac(k);
            if (OperatingSystem.IsLinux()) return Linux(k);
        }
        catch (Exception e) { return e.Message; }
        return "Not on this computer";
    }

    // ---- Windows ----

    private static string? Windows(Kind k)
    {
        switch (k)
        {
            case Kind.Sleep:
                // Older sleep (S3) through SetSuspendState; handhelds and most new PCs use Modern Standby instead, which
                // that call can't start: turning the screen off is how Windows itself goes into it.
                if (SetSuspendState(false, false, false)) return null;
                PostMessage(0xFFFF, 0x0112, 0xF170, 2); // HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, off
                return null;
            case Kind.Lock: return LockWorkStation() ? null : "Windows didn't lock";
            case Kind.SignOut: return ExitWindowsEx(0, 0) ? null : "Windows didn't sign out"; // EWX_LOGOFF: apps can still save
            case Kind.Restart: return Start("shutdown.exe", "/r", "/t", "0");
            default: return Start("shutdown.exe", "/s", "/t", "0");
        }
    }

    [DllImport("powrprof.dll")] private static extern bool SetSuspendState(bool hibernate, bool force, bool disableWake);
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("user32.dll")] private static extern bool ExitWindowsEx(uint flags, uint reason);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    // ---- macOS ----

    private static string? Mac(Kind k) => k switch
    {
        Kind.Sleep => Ok(HostShell.Run("pmset", ["sleepnow"], 5000), "macOS didn't sleep"),
        // The screen off: locked, with macOS's default of asking for the password straight after.
        Kind.Lock => Ok(HostShell.Run("pmset", ["displaysleepnow"], 5000), "macOS didn't lock"),
        // Through System Events, the way the Apple menu does it: apps are asked to quit and can save. The first time,
        // macOS asks whether Vexel may control System Events.
        Kind.SignOut => Ok(HostShell.Run("osascript", ["-e", "tell application \"System Events\" to log out"], 10_000), "macOS didn't log out"),
        Kind.Restart => Ok(HostShell.Run("osascript", ["-e", "tell application \"System Events\" to restart"], 10_000), "macOS didn't restart"),
        _ => Ok(HostShell.Run("osascript", ["-e", "tell application \"System Events\" to shut down"], 10_000), "macOS didn't shut down"),
    };

    // ---- Linux (from the Flatpak too, on the host) ----

    private static string? Linux(Kind k) => k switch
    {
        Kind.Sleep => Ok(HostShell.Run("systemctl", ["suspend"], 10_000), "Linux didn't sleep"),
        Kind.Lock => Ok(HostShell.Run("loginctl", ["lock-session"], 5000), "Linux didn't lock (no screen locker answered)"),
        Kind.SignOut => Ok(HostShell.Run("loginctl", ["terminate-session", Environment.GetEnvironmentVariable("XDG_SESSION_ID") ?? ""], 10_000), "Linux didn't log out"),
        Kind.Restart => Ok(HostShell.Run("systemctl", ["reboot"], 10_000), "Linux didn't restart"),
        _ => Ok(HostShell.Run("systemctl", ["poweroff"], 10_000), "Linux didn't shut down"),
    };

    private static string? Ok((int Code, string Output)? r, string fail) =>
        r is { Code: 0 } ? null : r is { Output.Length: > 0 } x ? $"{fail}: {x.Output.Split('\n')[0]}" : fail;

    private static string? Start(string exe, params string[] args)
    {
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })?.Dispose(); return null; }
        catch (Exception e) { return e.Message; }
    }

    // ---- Battery ----

    /// <summary>The battery's charge and whether it's charging (null: no battery).</summary>
    public static (int Percent, bool Charging)? Battery()
    {
        if (OperatingSystem.IsMacOS())
            return HostShell.Run("pmset", ["-g", "batt"], 3000) is { Code: 0 } r ? ParsePmset(r.Output) : null;
        return Native.WindowsStreaming.Battery() is { } b ? (b.Percent, !b.OnBattery) : null;
    }

    /// <summary>macOS's "pmset -g batt": " -InternalBattery-0 (id=…)	87%; charging; 1:02 remaining". Public for tests.</summary>
    public static (int Percent, bool Charging)? ParsePmset(string output)
    {
        var m = PmsetLine().Match(output);
        if (!m.Success) return null;
        string state = m.Groups[2].Value;
        bool charging = state is "charging" or "charged" or "finishing charge" || output.Contains("'AC Power'", StringComparison.Ordinal);
        return (Math.Clamp(int.Parse(m.Groups[1].Value), 0, 100), charging);
    }

    [GeneratedRegex(@"InternalBattery[^\t]*\t\s*(\d+)%;\s*([a-z ]+);")]
    private static partial Regex PmsetLine();
}
