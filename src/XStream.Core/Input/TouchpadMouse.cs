namespace XStream.Core.Input;

/// <summary>
/// A PlayStation controller's touchpad as a laptop touchpad, for PC streams: one finger moves the pointer, a click is
/// a left click (a right click with two fingers down), and two fingers moving up and down scroll. Fed the pad's extras
/// on every controller report; returns what to send. Not thread-safe (the input thread owns it).
/// </summary>
public sealed class TouchpadMouse
{
    /// <summary>Pointer pixels for a finger moved across the whole width of the pad.</summary>
    public double Speed { get; set; } = 1600;
    /// <summary>Wheel units (120 a notch) for two fingers moved down the whole height of the pad.</summary>
    public double ScrollSpeed { get; set; } = 1800;
    /// <summary>The DualSense pad is 1920 × 1080 points: a finger's Y step is worth this much of an X step.</summary>
    public const double Aspect = 1080.0 / 1920.0;

    /// <summary>What the touchpad did since the last report: pointer movement, wheel (positive: up), and the buttons held.</summary>
    public readonly record struct Output(int Dx, int Dy, int Wheel, bool Left, bool Right)
    {
        public bool Any => Dx != 0 || Dy != 0 || Wheel != 0;
    }

    private int _fingers;
    private float _x0, _y0, _x1, _y1;
    private double _fx, _fy, _fw;
    private bool _clickDown, _left, _right;

    public Output Update(in PadExtras e)
    {
        var f0 = e.Finger0; var f1 = e.Finger1;
        int n = (f0.Down ? 1 : 0) + (f1.Down ? 1 : 0);
        double dx = 0, dy = 0, wheel = 0;
        if (n == _fingers && n == 1)
        {
            // The same finger still down: it moves the pointer.
            var (x, y) = f0.Down ? (f0.X, f0.Y) : (f1.X, f1.Y);
            var (px, py) = f0.Down ? (_x0, _y0) : (_x1, _y1);
            dx = (x - px) * Speed;
            dy = (y - py) * Speed * Aspect;
        }
        else if (n == _fingers && n == 2 && !_clickDown)
        {
            // Two fingers: scroll, the way a laptop's does (fingers down moves the page down, like dragging it).
            double move = ((f0.Y - _y0) + (f1.Y - _y1)) / 2;
            wheel = move * ScrollSpeed;
        }
        // A different number of fingers: start again from where they are now (no jump).
        _fingers = n;
        _x0 = f0.X; _y0 = f0.Y; _x1 = f1.X; _y1 = f1.Y;

        // The click: which button it is is settled when it goes down (two fingers: right), and held until it's let go.
        if (e.TouchpadClick && !_clickDown) { _clickDown = true; if (n >= 2) _right = true; else _left = true; }
        else if (!e.TouchpadClick && _clickDown) { _clickDown = false; _left = _right = false; }

        _fx += dx; _fy += dy; _fw += wheel;
        int ox = (int)Math.Truncate(_fx), oy = (int)Math.Truncate(_fy), ow = (int)Math.Truncate(_fw);
        _fx -= ox; _fy -= oy; _fw -= ow;
        return new Output(ox, oy, ow, _left, _right);
    }

    /// <summary>
    /// The pad's own buttons with the touchpad taken out: SDL reports a PlayStation touchpad click as View, which the
    /// PC shouldn't get while the touchpad is the mouse (Create, which is also View, still is).
    /// </summary>
    public static Xbox.GamepadButtons WithoutClick(Xbox.GamepadButtons b, in PadExtras e) =>
        e.TouchpadClick && !e.CreateButton ? b & ~Xbox.GamepadButtons.View : b;
}
