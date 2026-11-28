using System.Runtime.InteropServices;
using XStream.Core.Input;

namespace XStream.Core.Video;

/// <summary>
/// Touchscreen fingers for the on-screen touch controls. SDL reports each finger (down, moving, up) as a fraction of
/// the window; they're turned into overlay coordinates here, the same way clicks are. Only real touchscreens count: a
/// Mac trackpad also reports fingers, but those aren't touches on the picture.
///
/// SDL also turns the first finger into mouse clicks. When that finger is on a touch control, its clicks are dropped,
/// so pressing A on the screen doesn't also open the stream's menu bar; a tap anywhere else still does.
/// </summary>
public sealed unsafe partial class VideoWindow
{
    private const uint EventFingerDown = 0x700, EventFingerUp = 0x701, EventFingerMotion = 0x702;
    private const uint TouchMouseId = 0xFFFFFFFF;
    private const int TouchDeviceDirect = 1;

    [DllImport(Lib)] private static extern int SDL_GetTouchDeviceType(long touchId);

    /// <summary>The on-screen touch controls (null = none). Fingers go to them, in overlay coordinates.</summary>
    public TouchControls? Touch { get; set; }
    private bool _touchMouseHeld; // the touch-made mouse button is down on a control: drop its moves and release too

    /// <summary>True when the event was a finger, or a touch-made mouse event that belongs to the touch controls.</summary>
    private bool TouchEvent(uint type, byte* ev)
    {
        if (Touch is not { } touch || _mini) return false;
        if (type is EventFingerDown or EventFingerUp or EventFingerMotion)
        {
            long device = *(long*)(ev + 8), finger = *(long*)(ev + 16);
            if (!DirectTouch(device)) return false;
            var (x, y) = ToOverlay(*(float*)(ev + 24), *(float*)(ev + 28));
            var phase = type switch { EventFingerDown => TouchPhase.Down, EventFingerUp => TouchPhase.Up, _ => TouchPhase.Move };
            touch.OnTouch(phase, finger, x, y);
            return true;
        }
        if (type is EventMouseButtonDown or EventMouseButtonUp or EventMouseMotion && *(uint*)(ev + 12) == TouchMouseId)
        {
            if (type == EventMouseButtonDown)
            {
                // Mouse positions are window points; the overlay is in its own canvas.
                SDL_GetWindowSize(_win, out int ww, out int wh);
                var (x, y) = ToOverlay(*(int*)(ev + 20) / (float)Math.Max(1, ww), *(int*)(ev + 24) / (float)Math.Max(1, wh));
                _touchMouseHeld = touch.HitsControl(x, y);
                return _touchMouseHeld;
            }
            bool held = _touchMouseHeld;
            if (type == EventMouseButtonUp) _touchMouseHeld = false;
            return held;
        }
        return false;
    }

    private readonly Dictionary<long, bool> _touchDevices = [];

    private bool DirectTouch(long device)
    {
        if (_touchDevices.TryGetValue(device, out bool direct)) return direct;
        try { direct = SDL_GetTouchDeviceType(device) == TouchDeviceDirect; }
        catch (EntryPointNotFoundException) { direct = !OperatingSystem.IsMacOS(); } // SDL before 2.0.10: only Macs have trackpad fingers
        _touchDevices[device] = direct;
        return direct;
    }

    /// <summary>A point given as fractions of the window, in overlay coordinates (the overlay is fitted into the window).</summary>
    private (float X, float Y) ToOverlay(float nx, float ny)
    {
        var ov = Overlay;
        if (ov is null) return (nx * TouchControls.CanvasWidth, ny * TouchControls.CanvasHeight);
        var (ow, oh) = OutputSize();
        var r = FitRect(ov.Width, ov.Height, ow, oh);
        return ((float)((nx * ow - r.X) * ov.Width / Math.Max(1, r.W)), (float)((ny * oh - r.Y) * ov.Height / Math.Max(1, r.H)));
    }
}
