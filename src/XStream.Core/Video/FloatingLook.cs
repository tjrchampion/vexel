using System.Runtime.InteropServices;

namespace XStream.Core.Video;

/// <summary>
/// The mini player's "floating" look, from the window system itself: rounded corners and a soft shadow, like the
/// system's own floating video windows. macOS: the window's content is clipped to a rounded rectangle and macOS draws
/// its window shadow around that shape. Windows 11: DWM rounds the corners and adds its shadow (Windows 10 keeps square
/// corners, with the shadow). Linux: nothing here; the stream overlay draws a thin light edge instead.
/// </summary>
internal static unsafe class FloatingLook
{
    /// <summary>Corner radius in points (macOS) or the system's own rounding (Windows 11).</summary>
    public const double Radius = 12;

    /// <param name="window">The NSWindow (macOS) or HWND (Windows), from SDL_GetWindowWMInfo.</param>
    public static void Apply(IntPtr window, bool on)
    {
        if (window == IntPtr.Zero) return;
        try
        {
            if (OperatingSystem.IsMacOS()) Mac(window, on);
            else if (OperatingSystem.IsWindows()) Win(window, on);
        }
        catch (Exception) { /* a look, not a feature: the mini player still works square */ }
    }

    private static void Mac(IntPtr win, bool on)
    {
        IntPtr content = ObjC.Call(win, ObjC.Sel("contentView"));
        if (content == IntPtr.Zero) return;
        ObjC.VoidB(content, ObjC.Sel("setWantsLayer:"), true);
        IntPtr layer = ObjC.Call(content, ObjC.Sel("layer"));
        if (layer != IntPtr.Zero)
        {
            ObjC.VoidD(layer, ObjC.Sel("setCornerRadius:"), on ? Radius : 0);
            ObjC.VoidB(layer, ObjC.Sel("setMasksToBounds:"), on);
        }
        // A see-through window around the rounded content, so the corners show what's behind and the shadow follows them.
        ObjC.VoidB(win, ObjC.Sel("setOpaque:"), !on);
        ObjC.Void(win, ObjC.Sel("setBackgroundColor:"), ObjC.Call(ObjC.Class("NSColor"), ObjC.Sel(on ? "clearColor" : "blackColor")));
        ObjC.VoidB(win, ObjC.Sel("setHasShadow:"), true);
        ObjC.Call(win, ObjC.Sel("invalidateShadow"));
    }

    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    private const int DwmwaWindowCornerPreference = 33, CornerDefault = 0, CornerRound = 2;

    private static void Win(IntPtr hwnd, bool on)
    {
        int corner = on ? CornerRound : CornerDefault;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int)); // Windows 10: not supported, square
        // A borderless window gets DWM's shadow once its frame reaches one pixel into it.
        var m = on ? new Margins { Left = 1, Right = 1, Top = 1, Bottom = 1 } : default;
        DwmExtendFrameIntoClientArea(hwnd, ref m);
    }
}
