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
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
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

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool on);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
