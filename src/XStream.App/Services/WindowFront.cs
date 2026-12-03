using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace XStream.App.Services;

/// <summary>
/// Switching between Vexel and a game. Windows only lets the app in front pass the front to another window, so Vexel
/// asking from behind a game borrows the game's input thread for a moment (the usual way round it). A Mac app comes
/// forward when it's opened again; Linux on X11 usually lets a window ask; Wayland and Steam's Game Mode don't.
/// </summary>
public static class WindowFront
{
    /// <summary>Brings Vexel's window to the front from behind another app.</summary>
    public static void Bring(Window window)
    {
        if (window.WindowState == WindowState.Minimized) { if (window is Views.MainWindow main) main.Unminimise(); else window.WindowState = WindowState.Normal; }
        window.Show();
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
        {
            try
            {
                var fg = GetForegroundWindow();
                uint fgThread = GetWindowThreadProcessId(fg, out _);
                uint me = GetCurrentThreadId();
                bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                if (attached) AttachThreadInput(me, fgThread, false);
            }
            catch { }
        }
        window.Activate();
        if (OperatingSystem.IsWindows() && !window.IsActive) { window.Topmost = true; window.Topmost = false; }
    }

    /// <summary>Puts a running game in front again. False when this system won't let Vexel (Linux: Vexel steps aside instead).</summary>
    public static bool Game(int? pid, string? program)
    {
        try
        {
            if (OperatingSystem.IsWindows() && pid is { } id)
            {
                using var p = Process.GetProcessById(id);
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero) return false;
                if (IsIconic(h)) ShowWindow(h, 9); // SW_RESTORE
                return SetForegroundWindow(h);
            }
            if (OperatingSystem.IsMacOS() && program is { } path && path.IndexOf(".app/", StringComparison.OrdinalIgnoreCase) is var i and > 0)
            {
                Process.Start(new ProcessStartInfo("/usr/bin/open", [path[..(i + 4)]]) { UseShellExecute = false })?.Dispose();
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>The window in front now (Windows), to give the front back to when the overlay closes.</summary>
    public static IntPtr Foreground() => OperatingSystem.IsWindows() ? GetForegroundWindow() : IntPtr.Zero;

    /// <summary>Gives the front back to a window (the game) after the overlay had it.</summary>
    public static void Restore(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        try { if (IsIconic(hwnd)) ShowWindow(hwnd, 9); SetForegroundWindow(hwnd); } catch { }
    }

    /// <summary>
    /// Windows: makes the overlay a tool window (never in Alt+Tab or the taskbar), always on top, and, when the game
    /// should keep the front, one that never takes it (WS_EX_NOACTIVATE).
    /// </summary>
    public static void MakeOverlay(Window window, bool noActivate, bool clickThrough = false)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;
        const int GwlExStyle = -20;
        const long ToolWindow = 0x80, TopMost = 0x8, NoActivate = 0x08000000, AppWindow = 0x40000;
        long style = GetWindowLongPtrW(hwnd, GwlExStyle).ToInt64();
        style = (style | ToolWindow | TopMost) & ~AppWindow;
        if (clickThrough) style |= 0x20 | 0x80000; // WS_EX_TRANSPARENT with WS_EX_LAYERED
        style = noActivate ? style | NoActivate : style & ~NoActivate;
        SetWindowLongPtrW(hwnd, GwlExStyle, new IntPtr(style));
        if (clickThrough) SetLayeredWindowAttributes(hwnd, 0, 255, 2);
        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x20); // HWND_TOPMOST; no size/move/activate; frame changed
    }

    /// <summary>Shows the overlay without taking the front from the game.</summary>
    public static void ShowWithoutActivating(Window window)
    {
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != IntPtr.Zero)
            ShowWindow(hwnd, 8); // SW_SHOWNA
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    /// <summary>Windows: a full-screen window that doesn't reach every edge of its screen is stretched to it (over the taskbar).</summary>
    public static void Cover(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;
        var mi = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref mi) || !GetWindowRect(hwnd, out var r)) return;
        var m = mi.Monitor;
        if (r.L == m.L && r.T == m.T && r.R == m.R && r.B == m.B) return;
        StreamLauncher.Trace($"Full screen: the window was {r.L},{r.T} to {r.R},{r.B} on a screen {m.L},{m.T} to {m.R},{m.B}; stretched to it");
        SetWindowPos(hwnd, IntPtr.Zero, m.L, m.T, m.R - m.L, m.B - m.T, 0x4 | 0x10 | 0x20); // same order, not activated, frame changed
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool on);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
