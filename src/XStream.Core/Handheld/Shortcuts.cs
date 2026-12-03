using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// The quick menu's shortcuts (as in Armoury Crate's Command Center): a screenshot, the on-screen keyboard, the task
/// manager, the desktop, and the system's Wi-Fi and Bluetooth settings. Each returns null when it worked, else why not; <see cref="Has"/> says which this computer
/// offers.
/// </summary>
public static class Shortcuts
{
    public enum Kind { Screenshot, Keyboard, TaskManager, Desktop, Wifi, Bluetooth, SystemSettings }

    public static bool Has(Kind k) => k switch
    {
        Kind.Keyboard => OperatingSystem.IsWindows() || OperatingSystem.IsLinux(),
        // Steam's Game Mode has no desktop to open settings on: Steam's own settings have Wi-Fi and Bluetooth there.
        Kind.Wifi or Kind.Bluetooth => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || (OperatingSystem.IsLinux() && !InGameMode),
        _ => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() || OperatingSystem.IsLinux(),
    };

    /// <summary>Saves what's on screen now (Windows: Pictures\Screenshots; Mac: the Desktop; Linux: the desktop's own tool).</summary>
    public static string? Screenshot()
    {
        if (OperatingSystem.IsWindows()) { Keys(VkLWin, VkSnapshot); return null; }
        if (OperatingSystem.IsMacOS())
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"Vexel {DateTime.Now:yyyy-MM-dd 'at' HH.mm.ss}.png");
            return HostShell.Run("screencapture", ["-x", file], 10_000) is { Code: 0 } ? null : "macOS refused the screenshot";
        }
        foreach (var (tool, args) in new (string, string[])[] { ("spectacle", ["-b", "-n", "-f"]), ("gnome-screenshot", []), ("grim", []) })
            if (HostShell.Run(tool, args, 10_000) is { Code: 0 }) return null;
        return "No screenshot tool found (Spectacle, GNOME Screenshot or grim). In Steam's Game Mode: Steam + R1.";
    }

    /// <summary>The on-screen keyboard: Windows' touch keyboard (or the classic one); Steam's on Linux.</summary>
    public static string? Keyboard()
    {
        if (OperatingSystem.IsWindows())
        {
            if (ToggleTouchKeyboard()) return null;
            return Start("osk.exe") ? null : "Couldn't open the on-screen keyboard";
        }
        if (OperatingSystem.IsLinux())
            return HostShell.Run("xdg-open", ["steam://open/keyboard"], 5000) is { Code: 0 } ? null : "The on-screen keyboard needs Steam running";
        return "Not on this computer";
    }

    /// <summary>
    /// Is Windows' touch keyboard on screen? Asked of the input pane itself: on Windows 11 the keyboard's windows don't say.
    /// </summary>
    public static unsafe bool KeyboardUp()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var clsid = new Guid("D5120AA3-46BA-44C5-822D-CA8092C1FC72");
            var iid = new Guid("5752238B-24F0-495A-82F1-2FD593056796");
            IntPtr pane;
            CoInitializeEx(0, 0x2);
            if (CoCreateInstance(&clsid, 0, 0x1, &iid, &pane) != 0 || pane == 0) return false; // CLSCTX_INPROC_SERVER
            var vtbl = *(IntPtr**)pane;
            int* rect = stackalloc int[4];
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[6])(pane, rect); // IFrameworkInputPane.Location
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(pane);
            return hr == 0 && rect[2] > rect[0] && rect[3] > rect[1];
        }
        catch { return false; }
    }

    /// <summary>Brings the system's keyboard up (and never away). False: there isn't one here, or it didn't come.</summary>
    public static bool ShowKeyboard()
    {
        if (OperatingSystem.IsLinux()) return (InGameMode || Native.SteamDeck.IsDeckOrGameMode) && Keyboard() is null;
        if (!OperatingSystem.IsWindows()) return false;
        if (KeyboardUp()) return true;
        if (!ToggleTouchKeyboard()) return false;
        for (int i = 0; i < 20; i++) { Thread.Sleep(100); if (KeyboardUp()) return true; }
        return false;
    }

    public static string? TaskManager()
    {
        if (OperatingSystem.IsWindows()) return Start("taskmgr.exe") ? null : "Couldn't open Task Manager";
        if (OperatingSystem.IsMacOS()) return HostShell.Run("open", ["-a", "Activity Monitor"], 5000) is { Code: 0 } ? null : "Couldn't open Activity Monitor";
        foreach (var tool in new[] { "plasma-systemmonitor", "gnome-system-monitor", "ksysguard", "mission-center" })
            if (HostShell.Run("sh", ["-c", $"command -v {tool} >/dev/null && ({tool} >/dev/null 2>&1 &)"], 5000) is { Code: 0 }) return null;
        return "No system monitor found";
    }

    /// <summary>Windows: every window out of the way (Win+D). Elsewhere the app minimises Vexel itself.</summary>
    public static string? Desktop()
    {
        if (OperatingSystem.IsWindows()) { Keys(VkLWin, 0x44); return null; }
        return null;
    }

    internal static bool InGameMode =>
        string.Equals(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"), "gamescope", StringComparison.OrdinalIgnoreCase)
        || Environment.GetEnvironmentVariable("GAMESCOPE_WAYLAND_DISPLAY") is { Length: > 0 };

    /// <summary>What the system's settings are called: Windows Settings, System Settings (Mac), Steam's in Game Mode.</summary>
    public static string SystemSettingsName =>
        OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : InGameMode ? "Steam" : "System";

    /// <summary>The system's Wi-Fi or Bluetooth settings, or all of them.</summary>
    public static string? Settings(Kind k)
    {
        if (k == Kind.SystemSettings)
        {
            if (OperatingSystem.IsWindows()) return Start("ms-settings:") ? null : "Couldn't open Windows Settings";
            if (OperatingSystem.IsMacOS()) return HostShell.Run("open", ["-b", "com.apple.systempreferences"], 5000) is { Code: 0 } ? null : "Couldn't open System Settings";
            // Game Mode: Steam's own settings (Wi-Fi, Bluetooth, display, sound live there).
            if (InGameMode) return HostShell.Run("xdg-open", ["steam://open/settings"], 5000) is { Code: 0 } ? null : "Couldn't open Steam's settings";
            foreach (var t in new[] { "systemsettings", "gnome-control-center", "xfce4-settings-manager", "cinnamon-settings" })
                if (HostShell.Run("sh", ["-c", $"command -v {t} >/dev/null && ({t} >/dev/null 2>&1 &)"], 5000) is { Code: 0 }) return null;
            return "No settings app found on this desktop";
        }
        bool wifi = k == Kind.Wifi;
        string what = wifi ? "Wi-Fi" : "Bluetooth";
        if (OperatingSystem.IsWindows()) return Start(wifi ? "ms-settings:network-wifi" : "ms-settings:bluetooth") ? null : $"Couldn't open {what} settings";
        if (OperatingSystem.IsMacOS())
            return HostShell.Run("open", [wifi ? "x-apple.systempreferences:com.apple.wifi-settings-extension" : "x-apple.systempreferences:com.apple.BluetoothSettings"], 5000)
                is { Code: 0 } ? null : $"Couldn't open {what} settings";
        // KDE (the Deck's desktop), then GNOME.
        var tries = wifi
            ? new[] { "systemsettings kcm_wifi", "systemsettings kcm_networkmanagement", "gnome-control-center wifi" }
            : new[] { "systemsettings kcm_bluetooth", "gnome-control-center bluetooth" };
        foreach (var t in tries)
        {
            string tool = t.Split(' ')[0];
            if (HostShell.Run("sh", ["-c", $"command -v {tool} >/dev/null && ({t} >/dev/null 2>&1 &)"], 5000) is { Code: 0 }) return null;
        }
        return $"No {what} settings found on this desktop";
    }

    private static bool Start(string exe)
    {
        try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose(); return true; }
        catch { return false; }
    }

    // ---- Windows: keys and the touch keyboard ----

    private const ushort VkLWin = 0x5B, VkSnapshot = 0x2C;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public KeyInput Ki; public long Pad; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; }
    [DllImport("user32.dll")] private static extern uint SendInput(uint n, Input[] inputs, int size);

    /// <summary>Windows: Win+Tab. False when the app in front won't take it (running as administrator).</summary>
    internal static bool TaskView() => Keys(VkLWin, 0x09);

    /// <summary>Presses the keys together, then lets go in reverse. False if Windows refused.</summary>
    private static bool Keys(params ushort[] vks)
    {
        var list = new List<Input>();
        foreach (var vk in vks) list.Add(new Input { Type = 1, Ki = new KeyInput { Vk = vk } });
        foreach (var vk in vks.Reverse()) list.Add(new Input { Type = 1, Ki = new KeyInput { Vk = vk, Flags = 2 } });
        return SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<Input>()) == list.Count;
    }

    /// <summary>Windows 10/11's touch keyboard through ITipInvocation.Toggle (starting TabTip first if it isn't running).</summary>
    private static unsafe bool ToggleTouchKeyboard()
    {
        try
        {
            if (Process.GetProcessesByName("TabTip").Length == 0)
            {
                string tabtip = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "microsoft shared", "ink", "TabTip.exe");
                if (!File.Exists(tabtip) || !Start(tabtip)) return false;
                Thread.Sleep(400);
            }
            var clsid = new Guid("4ce576fa-83dc-4F88-951c-9d0782b4e376");
            var iid = new Guid("37c994e7-432b-4834-a2f7-dce1f13b834b");
            IntPtr tip;
            CoInitializeEx(0, 0x2);
            if (CoCreateInstance(&clsid, 0, 0x4, &iid, &tip) != 0 || tip == 0) return false; // CLSCTX_LOCAL_SERVER
            var vtbl = *(IntPtr**)tip;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtbl[3])(tip, GetDesktopWindow());
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(tip);
            return hr == 0;
        }
        catch { return false; }
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern unsafe int CoCreateInstance(Guid* clsid, IntPtr outer, uint context, Guid* iid, IntPtr* obj);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
}
