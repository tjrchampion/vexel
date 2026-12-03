using System.Diagnostics;
using System.Runtime.InteropServices;
using XStream.Core.Config;

namespace XStream.Core.Handheld;

/// <summary>
/// Who answers the Xbox button: Windows' Game Bar, or Vexel. Game Bar's own switch for it (Windows Settings › Gaming ›
/// Game Bar) is flipped while Vexel runs, so a press never opens both; what it was before is kept in a file and put
/// back when Vexel closes (or the next time it starts, after a crash).
/// </summary>
public static class GameBarButton
{
    private const string Key = @"Software\Microsoft\GameBar", Name = "UseNexusForGameBarEnabled";
    private static string StateFile => Path.Combine(AppPaths.Root, "gamebar-button.txt");
    private static bool? _set;

    /// <summary>Game Bar opens on the Xbox button (true) or not. Writes only when it changes.</summary>
    public static void Set(bool gameBar, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows() || _set == gameBar) return;
        _set = gameBar;
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key);
            if (!File.Exists(StateFile)) File.WriteAllText(StateFile, k.GetValue(Name) is int was ? was.ToString() : "");
            k.SetValue(Name, gameBar ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            log?.Invoke("Xbox button: " + (gameBar ? "Game Bar's" : "Vexel's"));
        }
        catch (Exception e) { log?.Invoke("Xbox button: Windows refused: " + e.Message); }
    }

    /// <summary>Puts back what it was before Vexel (nothing to do if Vexel never changed it).</summary>
    public static void Restore()
    {
        _set = null;
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (!File.Exists(StateFile)) return;
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(Key))
                if (int.TryParse(File.ReadAllText(StateFile), out int was)) k.SetValue(Name, was, Microsoft.Win32.RegistryValueKind.DWord);
                else k.DeleteValue(Name, throwOnMissingValue: false);
            File.Delete(StateFile);
        }
        catch { /* tried again at the next start */ }
    }
}

/// <summary>The system's app switcher, opened by Vexel when a held button didn't bring it up by itself.</summary>
public static class AppSwitcher
{
    /// <summary>The window in front now: changed soon after a hold means the system answered it.</summary>
    public static IntPtr Front() => OperatingSystem.IsWindows() ? GetForegroundWindow() : IntPtr.Zero;

    /// <summary>Is the window in front one of Vexel's (the launcher or its stream)? Windows only.</summary>
    public static bool VexelInFront()
    {
        try
        {
            if (GetWindowThreadProcessId(GetForegroundWindow(), out uint pid) == 0) return false;
            if (pid == Environment.ProcessId) return true;
            using var p = Process.GetProcessById((int)pid);
            using var me = Process.GetCurrentProcess();
            return p.ProcessName.Equals(me.ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Is the system's switcher (or Game Bar) in front? Any other change of window isn't an answer to the hold: Vexel's own overlay closing is one too.</summary>
    public static bool Showing()
    {
        try
        {
            var w = GetForegroundWindow();
            if (w == IntPtr.Zero || GetWindowThreadProcessId(w, out uint pid) == 0) return false;
            var cls = new System.Text.StringBuilder(128);
            GetClassNameW(w, cls, cls.Capacity);
            using var p = Process.GetProcessById((int)pid);
            return IsSwitcher(p.ProcessName, cls.ToString());
        }
        catch { return false; }
    }

    /// <summary>Public for tests.</summary>
    public static bool IsSwitcher(string process, string cls) =>
        process.Equals("explorer", StringComparison.OrdinalIgnoreCase)
            ? cls is "XamlExplorerHostIslandWindow" or "MultitaskingViewFrame" or "TaskSwitcherWnd" or "ForegroundStaging" or "TaskSwitcherOverlayWnd"
            : process.StartsWith("GameBar", StringComparison.OrdinalIgnoreCase) || process.StartsWith("XboxGameBar", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hwnd, System.Text.StringBuilder s, int max);

    /// <summary>
    /// Windows: Task View (the task switcher in the full screen experience), by Win+Tab. Mac: Mission Control. KDE: the
    /// overview. False where there's none to open (Steam's Game Mode, Vexel instead of the desktop).
    /// </summary>
    public static bool Open()
    {
        if (OperatingSystem.IsWindows())
        {
            if (Process.GetProcessesByName("explorer").Length == 0) return false; // no desktop: no Task View either
            return Shortcuts.TaskView();
        }
        if (OperatingSystem.IsMacOS()) return HostShell.Run("open", ["-a", "Mission Control"], 5000) is { Code: 0 };
        if (!OperatingSystem.IsLinux() || Shortcuts.InGameMode) return false;
        foreach (var tool in new[] { "qdbus6", "qdbus" })
            if (HostShell.Run(tool, ["org.kde.kglobalaccel", "/component/kwin", "invokeShortcut", "Overview"], 3000) is { Code: 0 }) return true;
        return false;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
