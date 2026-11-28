using XStream.Core.Xbox;

namespace XStream.Core.PlayStation;

/// <summary>DualSense / DualShock 4 buttons.</summary>
[Flags]
public enum PsButtons : uint
{
    None = 0, Cross = 1, Circle = 2, Square = 4, Triangle = 8, L1 = 16, R1 = 32, L3 = 64, R3 = 128,
    Options = 256, Create = 512, PS = 1024, Touchpad = 2048,
    Up = 4096, Down = 8192, Left = 16384, Right = 32768,
}

/// <summary>A finger on the touchpad: X across and Y down, 0..65535 over the whole pad (the helper scales to the console's own range).</summary>
public readonly record struct PsTouch(bool Down, ushort X, ushort Y);

/// <summary>Motion for the console: gyro (rad/s) and accelerometer (g) as the controller's sensors read them, and their time (µs; 0 = unknown).</summary>
public readonly record struct PsMotion(bool Has, float GyroX, float GyroY, float GyroZ, float AccelX, float AccelY, float AccelZ, ulong TimestampUs = 0);

/// <summary>
/// One controller state for the console: buttons, sticks (-32768..32767, right and down positive, as on the
/// controller itself), triggers (0..255), up to two touchpad fingers and motion. The helper protocol's PAD frame
/// carries it (<see cref="PsHelperProtocol.Pad(in PsControllerState)"/>).
/// </summary>
public readonly record struct PsControllerState(PsButtons Buttons, short LeftX, short LeftY, short RightX, short RightY, byte L2, byte R2,
    PsTouch Touch0 = default, PsTouch Touch1 = default, PsMotion Motion = default)
{
    public const ushort TouchCentre = 32768;
    public static PsControllerState Idle => new(PsButtons.None, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// Vexel's controller (Xbox layout, whatever pad is plugged in) as a PlayStation controller. A is Cross, B Circle,
/// X Square, Y Triangle, the bumpers L1/R1, Menu is Options and the Xbox button PS. The Xbox pad has no touchpad:
/// View presses it (a finger in the middle and a click, which is what most games use it for), and View with LB is
/// Create (Share).
/// </summary>
public static class PsInputMap
{
    private static readonly (GamepadButtons from, PsButtons to)[] Pairs =
    [
        (GamepadButtons.A, PsButtons.Cross), (GamepadButtons.B, PsButtons.Circle), (GamepadButtons.X, PsButtons.Square), (GamepadButtons.Y, PsButtons.Triangle),
        (GamepadButtons.LeftShoulder, PsButtons.L1), (GamepadButtons.RightShoulder, PsButtons.R1),
        (GamepadButtons.LeftThumb, PsButtons.L3), (GamepadButtons.RightThumb, PsButtons.R3),
        (GamepadButtons.Menu, PsButtons.Options), (GamepadButtons.Nexus, PsButtons.PS),
        (GamepadButtons.DPadUp, PsButtons.Up), (GamepadButtons.DPadDown, PsButtons.Down), (GamepadButtons.DPadLeft, PsButtons.Left), (GamepadButtons.DPadRight, PsButtons.Right),
    ];

    /// <summary>-1..1 to -32768..32767; <paramref name="invert"/> for Y (Vexel's up is positive, the console's down).</summary>
    public static short Axis(float v, bool invert) => (short)Math.Clamp((int)MathF.Round((invert ? -v : v) * 32767f), -32768, 32767);
    /// <summary>0..1 across or down the touchpad to 0..65535.</summary>
    public static ushort TouchPos(float v) => (ushort)Math.Clamp((int)MathF.Round(v * 65535f), 0, 65535);
    public static byte Trigger(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255), 0, 255);

    /// <summary>
    /// A frame for the console. From a PlayStation controller, its own Create, touchpad click and fingers go across
    /// as they are; from any other controller, View is the touchpad (with LB: Create). The controller's motion
    /// (gyro and accelerometer, where it has them and motion is enabled) goes across from any controller.
    /// </summary>
    public static PsControllerState From(in GamepadState s, in XStream.Core.Input.PadExtras extras)
    {
        var m = extras.Motion;
        var motion = m.Has ? new PsMotion(true, m.GyroX, m.GyroY, m.GyroZ, m.AccelX, m.AccelY, m.AccelZ, m.TimestampUs) : default;
        if (extras.Kind != XStream.Core.Input.PadKind.PlayStation) return From(s) with { Motion = motion };
        var b = PsButtons.None;
        foreach (var (from, to) in Pairs) if (from != GamepadButtons.View && (s.Buttons & from) != 0) b |= to;
        if (extras.CreateButton) b |= PsButtons.Create;
        if (extras.TouchpadClick) b |= PsButtons.Touchpad;
        static PsTouch T(XStream.Core.Input.PadFinger f) => f.Down ? new PsTouch(true, TouchPos(f.X), TouchPos(f.Y)) : default;
        return new PsControllerState(b, Axis(s.LeftX, false), Axis(s.LeftY, true), Axis(s.RightX, false), Axis(s.RightY, true),
            Trigger(s.LeftTrigger), Trigger(s.RightTrigger), T(extras.Finger0), T(extras.Finger1), motion);
    }

    public static PsControllerState From(in GamepadState s)
    {
        var b = PsButtons.None;
        foreach (var (from, to) in Pairs) if ((s.Buttons & from) != 0) b |= to;
        var touch = default(PsTouch); // no finger
        bool view = (s.Buttons & GamepadButtons.View) != 0;
        if (view && (s.Buttons & GamepadButtons.LeftShoulder) != 0) b = (b & ~PsButtons.L1) | PsButtons.Create;
        else if (view)
        {
            b |= PsButtons.Touchpad;
            touch = new PsTouch(true, PsControllerState.TouchCentre, PsControllerState.TouchCentre);
        }
        return new PsControllerState(b, Axis(s.LeftX, false), Axis(s.LeftY, true), Axis(s.RightX, false), Axis(s.RightY, true),
            Trigger(s.LeftTrigger), Trigger(s.RightTrigger), touch, default);
    }
}
