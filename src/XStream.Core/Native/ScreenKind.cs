using System.Runtime.InteropServices;

namespace XStream.Core.Native;

/// <summary>Is a window on the computer's own built-in screen, or one plugged in (a handheld docked to a TV)?</summary>
public static unsafe class ScreenKind
{
    /// <summary>True: built in. False: another screen. Null: can't tell.</summary>
    public static bool? IsBuiltIn(IntPtr window, string? screenName)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows(window);
            if (OperatingSystem.IsLinux()) return Linux(screenName, "/sys/class/drm");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Windows' name for how a screen is connected (DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY). Public for tests.</summary>
    public static bool Internal(uint technology) => technology is 0x80000000 or 6 or 11 or 13; // internal, LVDS, embedded DisplayPort, embedded UDI

    private static bool? Windows(IntPtr window)
    {
        IntPtr monitor = MonitorFromWindow(window, 2);
        byte* info = stackalloc byte[104];
        new Span<byte>(info, 104).Clear();
        *(uint*)info = 104;
        if (!GetMonitorInfoW(monitor, info)) return null;
        string name = Name(info + 40);
        if (GetDisplayConfigBufferSizes(2, out uint paths, out uint modes) != 0 || paths is 0 or > 64 || modes > 256) return null;
        byte[] p = new byte[paths * 72], m = new byte[Math.Max(1, modes) * 64];
        bool? found = null;
        fixed (byte* pp = p, mp = m)
        {
            if (QueryDisplayConfig(2, ref paths, pp, ref modes, mp, IntPtr.Zero) != 0) return null;
            byte* source = stackalloc byte[84];
            for (int i = 0; i < paths; i++)
            {
                byte* path = pp + 72 * i;
                new Span<byte>(source, 84).Clear();
                *(uint*)source = 1; *(uint*)(source + 4) = 84;
                *(long*)(source + 8) = *(long*)path; *(uint*)(source + 16) = *(uint*)(path + 8);
                if (DisplayConfigGetDeviceInfo(source) != 0 || Name(source + 20) != name) continue;
                // The same picture on both (duplicated): the TV is what it's for.
                bool inside = Internal(*(uint*)(path + 36));
                found = found is null ? inside : found.Value && inside;
            }
        }
        return found;
    }

    private static string Name(byte* p) => new ReadOnlySpan<char>(p, 32) is var s && s.IndexOf('\0') is var n and >= 0 ? s[..n].ToString() : s.ToString();

    /// <summary>By the screen's own name if that's known ("eDP-1"), else by what's lit. Public for tests.</summary>
    public static bool? Linux(string? screenName, string drm)
    {
        static bool Inside(string n) => n.StartsWith("eDP", StringComparison.OrdinalIgnoreCase) || n.StartsWith("LVDS", StringComparison.OrdinalIgnoreCase) || n.StartsWith("DSI", StringComparison.OrdinalIgnoreCase);
        static bool Port(string n) => Inside(n) || new[] { "HDMI", "DP", "DVI", "VGA", "USB" }.Any(x => n.StartsWith(x, StringComparison.OrdinalIgnoreCase));
        if (screenName is { Length: > 0 } s && Port(s)) return Inside(s);
        if (!Directory.Exists(drm)) return null;
        bool own = false, other = false;
        foreach (var dir in Directory.GetDirectories(drm))
        {
            string n = Path.GetFileName(dir);
            int dash = n.IndexOf('-');
            string state = Path.Combine(dir, "enabled"), there = Path.Combine(dir, "status");
            if (!n.StartsWith("card", StringComparison.Ordinal) || dash < 0 || !File.Exists(state) || !File.Exists(there)) continue;
            if (File.ReadAllText(state).Trim() != "enabled" || File.ReadAllText(there).Trim() != "connected") continue;
            if (Inside(n[(dash + 1)..])) own = true; else other = true;
        }
        return own && !other ? true : other && !own ? false : null; // both lit: can't tell which it's on
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr w, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(IntPtr m, byte* info);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, byte* p, ref uint modes, byte* m, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(byte* packet);
}
