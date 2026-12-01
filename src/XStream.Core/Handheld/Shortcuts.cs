using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// The quick menu's shortcuts (as in Armoury Crate's Command Center): a screenshot, the on-screen keyboard, the task
/// manager and the desktop. Each returns null when it worked, else why not; <see cref="Has"/> says which this computer
/// offers.
/// </summary>
public static class Shortcuts
{
    public enum Kind { Screenshot, Keyboard, TaskManager, Desktop }

    public static bool Has(Kind k) => k switch
    {
        Kind.Keyboard => OperatingSystem.IsWindows() || OperatingSystem.IsLinux(),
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

    /// <summary>Presses the keys together, then lets go in reverse.</summary>
    private static void Keys(params ushort[] vks)
    {
        var list = new List<Input>();
        foreach (var vk in vks) list.Add(new Input { Type = 1, Ki = new KeyInput { Vk = vk } });
        foreach (var vk in vks.Reverse()) list.Add(new Input { Type = 1, Ki = new KeyInput { Vk = vk, Flags = 2 } });
        SendInput((uint)list.Count, list.ToArray(), Marshal.SizeOf<Input>());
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
