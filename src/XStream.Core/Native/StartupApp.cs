using System.Diagnostics;

namespace XStream.Core.Native;

/// <summary>
/// Starting Vexel with the computer, in couch mode. The system's own record is the truth (nothing in settings.json to
/// drift out of step): Windows' Run key, a LaunchAgent on a Mac, an autostart entry on Linux. On a Steam Deck in Game
/// Mode nothing can start before Steam: Vexel in Steam's library is the way there.
///
/// And on Windows, the advanced choice: Vexel instead of the Windows desktop (the per-user shell, the way kiosk and
/// console-style setups do it). Boots faster and leaves more memory for games. If Vexel stops unexpectedly in that mode
/// it opens the desktop on the way out, and its menu has the desktop, sleep, restart and shut down.
/// </summary>
public static class StartupApp
{
    public const string ShellFlag = "--shell";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string WinlogonKey = @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string Name = "Vexel";
    private const string MacLabel = "io.github.tjrchampion.vexel";

    /// <summary>Can Vexel start with this computer? (Not on a Deck in Game Mode, where Steam comes first.)</summary>
    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        || (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("gamescope", StringComparison.OrdinalIgnoreCase) != true);

    /// <summary>What to run: this program, in couch mode.</summary>
    public static string[] Command(params string[] extra)
    {
        if (Local.LocalPaths.InFlatpak && Environment.GetEnvironmentVariable("FLATPAK_ID") is { } id)
            return ["flatpak", "run", id, CouchMode.Flag, .. extra];
        string exe = Environment.ProcessPath ?? "vexel";
        // A Mac app: open the bundle (so it's one app in the Dock), passing the switch through.
        if (OperatingSystem.IsMacOS() && exe.IndexOf(".app/Contents/MacOS/", StringComparison.Ordinal) is var i and > 0)
            return ["/usr/bin/open", "-a", exe[..(i + 4)], "--args", CouchMode.Flag, .. extra];
        return [exe, CouchMode.Flag, .. extra];
    }

    // ---- Start with the computer ---------------------------------------------------------------------------------

    public static bool IsEnabled
    {
        get
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
                    return k?.GetValue(Name) is string;
                }
                return File.Exists(EntryPath);
            }
            catch { return false; }
        }
    }

    /// <summary>Turns starting with the computer on or off. Null when it worked, else why not.</summary>
    public static string? SetEnabled(bool on)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) k.SetValue(Name, Quote(Command())); else k.DeleteValue(Name, false);
                return null;
            }
            if (!Supported) return "Steam's Game Mode starts first on a Steam Deck: add Vexel to Steam instead.";
            if (!on) { if (File.Exists(EntryPath)) File.Delete(EntryPath); return null; }
            Directory.CreateDirectory(Path.GetDirectoryName(EntryPath)!);
            File.WriteAllText(EntryPath, OperatingSystem.IsMacOS() ? LaunchAgent(Command()) : DesktopEntry(Command()));
            return null;
        }
        catch (Exception e) { return "Couldn't change it: " + e.Message; }
    }

    private static string EntryPath
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "LaunchAgents", MacLabel + ".plist");
            // The real ~/.config, also from inside the Flatpak (allowed: xdg-config/autostart).
            return Path.Combine(home, ".config", "autostart", "vexel.desktop");
        }
    }

    /// <summary>A Mac LaunchAgent that runs once at login. Public for tests.</summary>
    public static string LaunchAgent(string[] cmd) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>{MacLabel}</string>
          <key>ProgramArguments</key>
          <array>
        {string.Join("\n", cmd.Select(a => $"    <string>{System.Security.SecurityElement.Escape(a)}</string>"))}
          </array>
          <key>RunAtLoad</key><true/>
        </dict>
        </plist>
        """;

    /// <summary>A Linux autostart entry. Public for tests.</summary>
    public static string DesktopEntry(string[] cmd) => $"""
        [Desktop Entry]
        Type=Application
        Name=Vexel
        Comment=Start Vexel in couch mode
        Exec={string.Join(' ', cmd.Select(a => a.Contains(' ') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a))}
        Icon=io.github.tjrchampion.Vexel
        X-GNOME-Autostart-enabled=true
        """;

    private static string Quote(string[] cmd) => string.Join(' ', cmd.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a));

    // ---- Instead of the Windows desktop ----------------------------------------------------------------------------

    /// <summary>Is Vexel this user's Windows shell (instead of the desktop)?</summary>
    public static bool IsShell
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WinlogonKey);
                return k?.GetValue("Shell") is string s && s.Contains(ShellFlag, StringComparison.Ordinal);
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Makes Vexel (or the desktop again) what Windows starts at sign-in, for this user only. Takes effect at the next
    /// sign-in. Starting with the computer is turned off while it's the shell (it would start twice).
    /// </summary>
    public static string? SetShell(bool on)
    {
        if (!OperatingSystem.IsWindows()) return "Windows only";
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(WinlogonKey);
            if (on) { k.SetValue("Shell", Quote(Command(ShellFlag))); SetEnabled(false); }
            else k.DeleteValue("Shell", false); // back to the machine's own: explorer.exe
            return null;
        }
        catch (Exception e) { return "Couldn't change it: " + e.Message; }
    }

    /// <summary>Running as the shell right now (started with --shell)?</summary>
    public static bool RunningAsShell(IEnumerable<string> args) => OperatingSystem.IsWindows() && args.Contains(ShellFlag);

    /// <summary>Opens the Windows desktop (with no shell running, Explorer becomes it: taskbar, Start, the lot).</summary>
    public static void OpenDesktop()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false })?.Dispose(); }
        catch { }
    }

    // ---- Power, for when Vexel is all there is -------------------------------------------------------------------

    public static void Restart() => Power(["/r", "/t", "0"]);
    public static void ShutDown() => Power(["/s", "/t", "0"]);
    public static void Sleep()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { SetSuspendState(false, false, false); } catch { }
    }

    private static void Power(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Process.Start(new ProcessStartInfo("shutdown.exe", args) { UseShellExecute = false, CreateNoWindow = true })?.Dispose(); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("powrprof.dll")] private static extern bool SetSuspendState(bool hibernate, bool force, bool disableWake);
}
