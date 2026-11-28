using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>When the on-screen touch controls show.</summary>
public enum TouchControlsMode
{
    Off,
    /// <summary>Once the screen is touched, while no controller is connected (handhelds and tablets played by touch).</summary>
    Auto,
    Always,
}

public enum TouchPhase { Down, Move, Up }

public enum TouchKind { Stick, Button, DPad, Trigger }

/// <summary>
/// One on-screen control, in canvas coordinates. Round ones (sticks, A B X Y, the D-pad) use <see cref="R"/>;
/// rectangles (bumpers, triggers, View / Menu / Xbox) use <see cref="W"/> by <see cref="H"/> around the centre.
/// </summary>
public readonly record struct TouchControl(TouchKind Kind, string Label, float X, float Y, float R, uint Bits = 0, int Stick = 0, float W = 0, float H = 0)
{
    public bool IsRect => W > 0;

    /// <summary>Whether a point is on it, with a little slack so a thumb near the edge still counts.</summary>
    public bool Hit(float x, float y, float slack)
    {
        if (IsRect) return Math.Abs(x - X) <= W / 2 + slack && Math.Abs(y - Y) <= H / 2 + slack;
        float dx = x - X, dy = y - Y, r = R + slack;
        return dx * dx + dy * dy <= r * r;
    }
}

/// <summary>What the overlay needs to draw the controls: where they are, what's held, where the sticks are.</summary>
public sealed record TouchView(TouchControl[] Controls, uint Held, float LeftX, float LeftY, float RightX, float RightY, double Opacity);

/// <summary>
/// On-screen controls for touchscreens with no controller (Windows handhelds, tablets): two sticks, A B X Y, bumpers
/// and triggers, the D-pad, and View / Menu / Xbox, drawn translucent over the picture. Fingers come in from the
/// stream window (<see cref="OnTouch"/>, window thread); the input pump reads the result as a controller
/// (<see cref="Read"/>, input thread) and sends it like a real pad, through the layout's deadzones, remapping, turbo
/// and macros.
///
/// A finger that lands on a stick keeps it until lifted (it can wander off the stick's circle); a finger on the
/// buttons presses whatever is under it now, so a thumb can slide from A to B. A finger that lands on nothing is left
/// alone: the tap goes on to the stream (it brings up the menu bar).
/// </summary>
public sealed class TouchControls
{
    public const float CanvasWidth = 1920, CanvasHeight = 1080;
    public const double MinSize = 0.7, MaxSize = 1.4, MinOpacity = 0.15, MaxOpacity = 1;
    private const float Slack = 14;

    private readonly object _lock = new();
    private readonly Dictionary<long, Finger> _fingers = [];
    private TouchControl[] _controls;
    private GamepadState _state;
    private double _size, _opacity;
    private bool _touched;

    private struct Finger { public int Stick; public float X, Y; }

    public TouchControls(TouchControlsMode mode = TouchControlsMode.Auto, double size = 1, double opacity = 0.5)
    {
        _mode = (int)mode;
        _size = Math.Clamp(size, MinSize, MaxSize);
        _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
        _controls = Layout(_size);
    }

    public TouchControlsMode Mode { get => (TouchControlsMode)_mode; set { _mode = (int)value; Changed?.Invoke(); } }
    private volatile int _mode;

    /// <summary>A controller is connected (set by the input pump every poll): Auto steps aside.</summary>
    public bool RealPad { get => _realPad; set { if (_realPad == value) return; _realPad = value; Changed?.Invoke(); } }
    private volatile bool _realPad;

    /// <summary>True while something else has the input (the stream menu, typing, reconnecting): the controls hide and let go.</summary>
    public Func<bool>? Blocked { get; set; }

    /// <summary>Anything to redraw (a press, a stick moved, shown or hidden). Raised on the thread that changed it.</summary>
    public event Action? Changed;

    /// <summary>The controls are on screen (blocked or not).</summary>
    public bool Shown => Mode switch
    {
        TouchControlsMode.Always => true,
        TouchControlsMode.Auto => _touched && !_realPad,
        _ => false,
    };

    /// <summary>On screen and taking fingers.</summary>
    public bool Engaged => Shown && Blocked?.Invoke() != true;

    public double Size => _size;
    public double Opacity => _opacity;

    /// <summary>New size and opacity (settings changed).</summary>
    public void Configure(TouchControlsMode mode, double size, double opacity)
    {
        lock (_lock)
        {
            _size = Math.Clamp(size, MinSize, MaxSize);
            _opacity = Math.Clamp(opacity, MinOpacity, MaxOpacity);
            _controls = Layout(_size);
        }
        Mode = mode;
    }

    /// <summary>
    /// The layout at a size (1 = normal). Each control keeps its distance from its own corner, scaled, so a bigger
    /// layout grows in from the edges where the thumbs are.
    /// </summary>
    public static TouchControl[] Layout(double size)
    {
        float k = (float)Math.Clamp(size, MinSize, MaxSize);
        const float W = CanvasWidth, H = CanvasHeight;
        float L(float fromLeft) => fromLeft * k;
        float Rt(float fromRight) => W - fromRight * k;
        float B(float fromBottom) => H - fromBottom * k;
        float T(float fromTop) => fromTop * k;
        float bw = 170 * k, bh = 70 * k;
        uint Bit(GamepadButtons b) => (uint)b;
        return
        [
            new(TouchKind.Stick, "", L(270), B(330), 140 * k, Stick: 0),
            new(TouchKind.Stick, "", Rt(560), B(190), 120 * k, Stick: 1),
            new(TouchKind.DPad, "", L(560), B(180), 105 * k),
            new(TouchKind.Button, "A", Rt(230), B(250), 58 * k, Bit(GamepadButtons.A)),
            new(TouchKind.Button, "B", Rt(115), B(365), 58 * k, Bit(GamepadButtons.B)),
            new(TouchKind.Button, "X", Rt(345), B(365), 58 * k, Bit(GamepadButtons.X)),
            new(TouchKind.Button, "Y", Rt(230), B(480), 58 * k, Bit(GamepadButtons.Y)),
            new(TouchKind.Button, "LB", L(140), T(300), 0, Bit(GamepadButtons.LeftShoulder), W: bw, H: bh),
            new(TouchKind.Trigger, "LT", L(140), T(200), 0, ButtonModes.LeftTriggerBit, W: bw, H: bh),
            new(TouchKind.Button, "RB", Rt(140), T(300), 0, Bit(GamepadButtons.RightShoulder), W: bw, H: bh),
            new(TouchKind.Trigger, "RT", Rt(140), T(200), 0, ButtonModes.RightTriggerBit, W: bw, H: bh),
            new(TouchKind.Button, "View", W / 2 - 150 * k, T(200), 0, Bit(GamepadButtons.View), W: 110 * k, H: 56 * k),
            new(TouchKind.Button, "Xbox", W / 2, T(200), 0, Bit(GamepadButtons.Nexus), W: 110 * k, H: 56 * k),
            new(TouchKind.Button, "Menu", W / 2 + 150 * k, T(200), 0, Bit(GamepadButtons.Menu), W: 110 * k, H: 56 * k),
        ];
    }

    /// <summary>Whether a point (canvas coordinates) is on one of the controls while they're taking fingers (the window skips the mouse click a touch there makes).</summary>
    public bool HitsControl(float x, float y)
    {
        if (!Engaged) return false;
        lock (_lock) return Array.Exists(_controls, c => c.Hit(x, y, c.Kind == TouchKind.Stick ? c.R * 0.6f : Slack));
    }

    /// <summary>
    /// A finger on the touchscreen, in canvas coordinates (window thread). Returns true when the controls took it.
    /// The first touch of all brings the controls up (Auto) without pressing anything.
    /// </summary>
    public bool OnTouch(TouchPhase phase, long finger, float x, float y)
    {
        if (Mode == TouchControlsMode.Off) return false;
        if (!_touched && phase == TouchPhase.Down)
        {
            _touched = true;
            if (Mode == TouchControlsMode.Auto && !_realPad) { Changed?.Invoke(); return true; }
        }
        bool changed;
        lock (_lock)
        {
            if (!Engaged)
            {
                if (_fingers.Count == 0) return false;
                _fingers.Clear();
                changed = Recompute();
            }
            else
            {
                switch (phase)
                {
                    case TouchPhase.Down:
                    {
                        int stick = -1;
                        bool onControl = false;
                        foreach (var c in _controls)
                        {
                            if (!c.Hit(x, y, c.Kind == TouchKind.Stick ? c.R * 0.6f : Slack)) continue;
                            onControl = true;
                            if (c.Kind == TouchKind.Stick) { stick = c.Stick; break; }
                        }
                        if (!onControl) return false;
                        _fingers[finger] = new Finger { Stick = stick, X = x, Y = y };
                        break;
                    }
                    case TouchPhase.Move:
                        if (!_fingers.TryGetValue(finger, out var f)) return false;
                        f.X = x; f.Y = y;
                        _fingers[finger] = f;
                        break;
                    default:
                        if (!_fingers.Remove(finger)) return false;
                        break;
                }
                changed = Recompute();
            }
        }
        if (changed) Changed?.Invoke();
        return true;
    }

    /// <summary>Let go of every finger (the window lost focus, the controls were hidden).</summary>
    public void ReleaseAll()
    {
        bool changed;
        lock (_lock) { _fingers.Clear(); changed = Recompute(); }
        if (changed) Changed?.Invoke();
    }

    /// <summary>The virtual controller now (input thread): neutral while hidden or blocked.</summary>
    public GamepadState Read()
    {
        if (!Engaged) return default;
        lock (_lock) return _state;
    }

    /// <summary>For drawing.</summary>
    public TouchView View()
    {
        lock (_lock)
            return new TouchView(_controls, Held(_state), _state.LeftX, _state.LeftY, _state.RightX, _state.RightY, _opacity);
    }

    private static uint Held(in GamepadState s) =>
        (uint)s.Buttons | (s.LeftTrigger > 0 ? ButtonModes.LeftTriggerBit : 0) | (s.RightTrigger > 0 ? ButtonModes.RightTriggerBit : 0);

    /// <summary>The pad from the fingers down now (under the lock). True when it changed.</summary>
    private bool Recompute()
    {
        uint bits = 0;
        float lx = 0, ly = 0, rx = 0, ry = 0;
        foreach (var f in _fingers.Values)
        {
            if (f.Stick >= 0)
            {
                var c = Array.Find(_controls, k => k.Kind == TouchKind.Stick && k.Stick == f.Stick);
                float dx = (f.X - c.X) / c.R, dy = -(f.Y - c.Y) / c.R; // Y up is positive
                float m = MathF.Sqrt(dx * dx + dy * dy);
                if (m > 1) { dx /= m; dy /= m; }
                if (f.Stick == 0) { lx = dx; ly = dy; } else { rx = dx; ry = dy; }
                continue;
            }
            foreach (var c in _controls)
            {
                if (c.Kind == TouchKind.Stick || !c.Hit(f.X, f.Y, Slack)) continue;
                bits |= c.Kind == TouchKind.DPad ? DPad(f.X - c.X, f.Y - c.Y, c.R) : c.Bits;
            }
        }
        var s = new GamepadState(0, (GamepadButtons)(bits & 0xFFFF), lx, ly, rx, ry,
            (bits & ButtonModes.LeftTriggerBit) != 0 ? 1 : 0, (bits & ButtonModes.RightTriggerBit) != 0 ? 1 : 0);
        if (s == _state) return false;
        _state = s;
        return true;
    }

    /// <summary>D-pad direction(s) for a point relative to its centre: eight ways, nothing in the middle.</summary>
    public static uint DPad(float dx, float dy, float r)
    {
        if (dx * dx + dy * dy < r * r * 0.06f) return 0;
        double deg = Math.Atan2(-dy, dx) * 180 / Math.PI; // 0 = right, 90 = up
        if (deg < 0) deg += 360;
        int sector = (int)Math.Round(deg / 45) % 8;
        uint Up = (uint)GamepadButtons.DPadUp, Down = (uint)GamepadButtons.DPadDown, Left = (uint)GamepadButtons.DPadLeft, Right = (uint)GamepadButtons.DPadRight;
        return sector switch
        {
            0 => Right, 1 => Right | Up, 2 => Up, 3 => Up | Left, 4 => Left, 5 => Left | Down, 6 => Down, _ => Down | Right,
        };
    }
}
