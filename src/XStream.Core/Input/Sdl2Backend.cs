using System.Runtime.InteropServices;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>
/// SDL2 game-controller backend for macOS (and a fallback elsewhere). Install SDL2 with
/// `brew install sdl2`, or point XSTREAM_SDL2 at the library file.
/// Background events are enabled so input works without a focused window.
/// </summary>
public sealed class Sdl2Backend : IGamepadBackend
{
    private const string Lib = "SDL2";
    private const uint InitJoystick = 0x200, InitGameController = 0x2000;

    [DllImport(Lib)] private static extern int SDL_Init(uint flags);
    [DllImport(Lib)] private static extern int SDL_InitSubSystem(uint flags);
    [DllImport(Lib)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Lib)] private static extern int SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Lib)] private static extern int SDL_NumJoysticks();
    [DllImport(Lib)] private static extern int SDL_IsGameController(int index);
    [DllImport(Lib)] private static extern IntPtr SDL_GameControllerOpen(int index);
    [DllImport(Lib)] private static extern void SDL_GameControllerClose(IntPtr gc);
    [DllImport(Lib)] private static extern int SDL_GameControllerGetAttached(IntPtr gc);
    [DllImport(Lib)] private static extern void SDL_GameControllerUpdate();
    [DllImport(Lib)] private static extern byte SDL_GameControllerGetButton(IntPtr gc, int button);
    [DllImport(Lib)] private static extern short SDL_GameControllerGetAxis(IntPtr gc, int axis);
    [DllImport(Lib)] private static extern int SDL_GameControllerRumble(IntPtr gc, ushort low, ushort high, uint ms);
    [DllImport(Lib)] private static extern int SDL_GameControllerRumbleTriggers(IntPtr gc, ushort left, ushort right, uint ms);
    [DllImport(Lib)] private static extern IntPtr SDL_GetError();
    [DllImport(Lib)] private static extern int SDL_JoystickGetDeviceInstanceID(int index);
    // SDL 2.0.14+: sensors (gyro) and paddles. Missing in older builds: calls are guarded.
    [DllImport(Lib)] private static extern int SDL_GameControllerHasSensor(IntPtr gc, int type);
    [DllImport(Lib)] private static extern int SDL_GameControllerSetSensorEnabled(IntPtr gc, int type, int enabled);
    [DllImport(Lib)] private static extern unsafe int SDL_GameControllerGetSensorData(IntPtr gc, int type, float* data, int count);
    private const int SensorAccel = 1, SensorGyro = 2, ButtonPaddle1 = 16, ButtonBack = 4, ButtonMisc1 = 15, ButtonTouchpad = 20;
    // SDL 2.0.16+: raw effects (a DualSense's output report body); 2.26+: sensor readings with their own timestamp.
    [DllImport(Lib)] private static extern unsafe int SDL_GameControllerSendEffect(IntPtr gc, byte* data, int size);
    [DllImport(Lib)] private static extern unsafe int SDL_GameControllerGetSensorDataWithTimestamp(IntPtr gc, int type, out ulong timestampUs, float* data, int count);
    // SDL 2.0.12+: what kind of controller (SDL_GameControllerType); 2.0.14+: lightbar and touchpad.
    [DllImport(Lib)] private static extern int SDL_GameControllerTypeForIndex(int index);
    [DllImport(Lib)] private static extern IntPtr SDL_GameControllerPathForIndex(int index); // SDL 2.24+
    [DllImport(Lib)] private static extern int SDL_GameControllerSetLED(IntPtr gc, byte r, byte g, byte b);
    [DllImport(Lib)] private static extern int SDL_GameControllerGetNumTouchpadFingers(IntPtr gc, int touchpad);
    [DllImport(Lib)] private static extern int SDL_GameControllerGetTouchpadFinger(IntPtr gc, int touchpad, int finger, out byte state, out float x, out float y, out float pressure);
    private readonly PadKind[] _kinds = new PadKind[4];
    private readonly bool _skipXbox;

    /// <summary>SDL's controller type to ours (3 PS3, 4 PS4, 7 PS5; 5 and 11-13 Switch Pro and Joy-Cons; 1-2 Xbox).</summary>
    public static PadKind KindOf(int sdlType) => sdlType switch
    {
        1 or 2 => PadKind.Xbox,
        3 or 4 or 7 => PadKind.PlayStation,
        5 or 11 or 12 or 13 => PadKind.Switch,
        0 => PadKind.Xbox, // unknown: most are XInput-style pads
        _ => PadKind.Other,
    };
    /// <summary>SDL_CONTROLLER_TYPE_PS5: a DualSense or DualSense Edge (adaptive triggers, player lights, mic button).</summary>
    public static bool IsDualSense(int sdlType) => sdlType == 7;
    private bool _gyro, _motion, _extrasBroken, _timestampsBroken, _effectsBroken;
    private readonly PadExtras[] _extras = new PadExtras[4];
    private readonly PadLink[] _links = new PadLink[4];
    private bool _pathsBroken;
    private readonly bool[] _gyroOn = new bool[4], _accelOn = new bool[4], _dualSense = new bool[4];

    static Sdl2Backend() => XStream.Core.Native.NativeLibs.Ensure();

    private readonly IntPtr[] _pads = new IntPtr[4];
    private readonly int[] _ids = { -1, -1, -1, -1 };
    private readonly long[] _rumbleUntil = new long[4];
    private long _nextScan;

    public string Name => "SDL2";
    public int MaxPads => 4;

    /// <param name="skipXbox">Leave Xbox-type pads alone (Windows, where XInput reads those): only PlayStation, Switch
    /// and other controllers are opened.</param>
    public Sdl2Backend(bool skipXbox = false)
    {
        _skipXbox = skipXbox;
        SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
        SDL_SetHint("SDL_JOYSTICK_HIDAPI", "1");
        SDL_SetHint("SDL_JOYSTICK_HIDAPI_XBOX", skipXbox ? "0" : "1");
        // DualSense / DualShock 4 over Bluetooth: full reports (gyro, touchpad, lightbar), as over USB.
        SDL_SetHint("SDL_JOYSTICK_HIDAPI_PS4_RUMBLE", "1");
        SDL_SetHint("SDL_JOYSTICK_HIDAPI_PS5_RUMBLE", "1");
        if (SDL_InitSubSystem(InitJoystick | InitGameController) != 0)
            throw new InvalidOperationException("SDL2 init failed: " + Marshal.PtrToStringUTF8(SDL_GetError()));
    }

    public void Poll(Span<GamepadState> states, Span<bool> connected)
    {
        SDL_GameControllerUpdate(); // pumps joystick state; cheap
        long now = Environment.TickCount64;
        if (now >= _nextScan) { Scan(); _nextScan = now + 1000; }

        for (int i = 0; i < 4; i++)
        {
            var gc = _pads[i];
            if (gc == IntPtr.Zero || SDL_GameControllerGetAttached(gc) == 0)
            {
                if (gc != IntPtr.Zero) { SDL_GameControllerClose(gc); _pads[i] = IntPtr.Zero; _ids[i] = -1; _gyroOn[i] = _accelOn[i] = _dualSense[i] = false; _extras[i] = default; _links[i] = PadLink.Unknown; }
                connected[i] = false;
                continue;
            }
            connected[i] = true;
            Span<bool> b = stackalloc bool[15];
            for (int k = 0; k < 15; k++) b[k] = SDL_GameControllerGetButton(gc, k) != 0;
            // A PlayStation touchpad click is View on an Xbox (Create already is): handy in menus and maps.
            if (_kinds[i] == PadKind.PlayStation && SDL_GameControllerGetButton(gc, ButtonTouchpad) != 0) b[ButtonBack] = true;
            states[i] = Map((byte)i, b,
                SDL_GameControllerGetAxis(gc, 0), SDL_GameControllerGetAxis(gc, 1),
                SDL_GameControllerGetAxis(gc, 2), SDL_GameControllerGetAxis(gc, 3),
                SDL_GameControllerGetAxis(gc, 4), SDL_GameControllerGetAxis(gc, 5));
            if (_rumbleUntil[i] != 0 && now >= _rumbleUntil[i]) _rumbleUntil[i] = 0;
            ReadExtras(i, gc);
        }
    }

    public PadExtras Extras(int pad) => pad is >= 0 and < 4 ? _extras[pad] : default;
    public void EnableGyro(bool on) => _gyro = on;
    public void EnableMotion(bool on) => _motion = on;

    private unsafe void ReadExtras(int i, IntPtr gc)
    {
        var kind = _kinds[i];
        if (_extrasBroken) { _extras[i] = new PadExtras(0, 0, 0, false, kind); return; }
        try
        {
            byte paddles = 0;
            for (int k = 0; k < 4; k++) if (SDL_GameControllerGetButton(gc, ButtonPaddle1 + k) != 0) paddles |= (byte)(1 << k);
            float pitch = 0, yaw = 0; bool has = false;
            PadMotion motion = default;
            if (_gyro || _motion)
            {
                if (!_gyroOn[i] && SDL_GameControllerHasSensor(gc, SensorGyro) != 0) _gyroOn[i] = SDL_GameControllerSetSensorEnabled(gc, SensorGyro, 1) == 0;
                if (_gyroOn[i])
                {
                    float* d = stackalloc float[3];
                    if (SDL_GameControllerGetSensorData(gc, SensorGyro, d, 3) == 0)
                    {
                        pitch = d[0]; yaw = d[1]; has = true;
                        if (_motion) motion = ReadMotion(gc, i, d);
                    }
                }
            }
            bool create = false, click = false, mute = false; PadFinger f0 = default, f1 = default;
            if (kind == PadKind.PlayStation)
            {
                create = SDL_GameControllerGetButton(gc, ButtonBack) != 0;
                click = SDL_GameControllerGetButton(gc, ButtonTouchpad) != 0;
                mute = _dualSense[i] && SDL_GameControllerGetButton(gc, ButtonMisc1) != 0; // a DualSense's mic button
                f0 = Finger(gc, 0);
                f1 = Finger(gc, 1);
            }
            _extras[i] = new PadExtras(paddles, pitch, yaw, has, kind, create, click, f0, f1, motion, mute, _dualSense[i], _links[i]);
        }
        catch (EntryPointNotFoundException) { _extrasBroken = true; } // SDL older than 2.0.14
    }

    /// <summary>Gyro (already read into <paramref name="gyro"/>) plus the accelerometer in g, with the sensor's timestamp where SDL has one.</summary>
    private unsafe PadMotion ReadMotion(IntPtr gc, int i, float* gyro)
    {
        if (!_accelOn[i] && SDL_GameControllerHasSensor(gc, SensorAccel) != 0) _accelOn[i] = SDL_GameControllerSetSensorEnabled(gc, SensorAccel, 1) == 0;
        float* a = stackalloc float[3];
        a[0] = a[1] = a[2] = 0;
        if (_accelOn[i]) SDL_GameControllerGetSensorData(gc, SensorAccel, a, 3);
        ulong ts = 0;
        if (!_timestampsBroken)
            try
            {
                float* g2 = stackalloc float[3];
                if (SDL_GameControllerGetSensorDataWithTimestamp(gc, SensorGyro, out ts, g2, 3) != 0) ts = 0;
            }
            catch (EntryPointNotFoundException) { _timestampsBroken = true; } // SDL older than 2.26: the helper times it on arrival
        const float g = PadMotion.StandardGravity;
        return new PadMotion(true, gyro[0], gyro[1], gyro[2], a[0] / g, a[1] / g, a[2] / g, ts);
    }

    public unsafe bool SendDualSenseEffect(int pad, ReadOnlySpan<byte> effect)
    {
        if (pad is < 0 or > 3 || _pads[pad] == IntPtr.Zero || !_dualSense[pad] || _effectsBroken) return false;
        try { fixed (byte* p = effect) return SDL_GameControllerSendEffect(_pads[pad], p, effect.Length) == 0; }
        catch (EntryPointNotFoundException) { _effectsBroken = true; return false; } // SDL older than 2.0.16
    }

    public bool SetLightbar(int pad, byte r, byte g, byte b)
    {
        if (pad is < 0 or > 3 || _pads[pad] == IntPtr.Zero || _kinds[pad] != PadKind.PlayStation) return false;
        try { return SDL_GameControllerSetLED(_pads[pad], r, g, b) == 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static PadFinger Finger(IntPtr gc, int finger) =>
        SDL_GameControllerGetTouchpadFinger(gc, 0, finger, out byte down, out float x, out float y, out _) == 0 && down != 0
            ? new PadFinger(true, Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1)) : default;

    private void Scan()
    {
        int n = SDL_NumJoysticks();
        for (int j = 0; j < n; j++)
        {
            if (SDL_IsGameController(j) == 0) continue;
            int id = SDL_JoystickGetDeviceInstanceID(j);
            if (Array.IndexOf(_ids, id) >= 0) continue; // already open
            var kind = PadKind.Xbox;
            bool dualSense = false;
            try { int type = SDL_GameControllerTypeForIndex(j); kind = KindOf(type); dualSense = IsDualSense(type); } catch (EntryPointNotFoundException) { }
            if (_skipXbox && kind == PadKind.Xbox) continue; // XInput has it
            int slot = Array.IndexOf(_pads, IntPtr.Zero);
            if (slot < 0) break;
            var gc = SDL_GameControllerOpen(j);
            if (gc == IntPtr.Zero) continue;
            _pads[slot] = gc;
            _ids[slot] = id;
            _kinds[slot] = kind;
            _dualSense[slot] = dualSense;
            _links[slot] = kind == PadKind.PlayStation ? LinkOf(j) : PadLink.Unknown;
            // A PlayStation controller's lightbar in Vexel green.
            if (kind == PadKind.PlayStation) try { SDL_GameControllerSetLED(gc, 0x3D, 0xDC, 0x97); } catch (EntryPointNotFoundException) { }
        }
    }

    /// <summary>USB or Bluetooth, from the controller's HID path (once, when it's opened).</summary>
    private PadLink LinkOf(int index)
    {
        if (_pathsBroken) return PadLink.Unknown;
        try { return PadLinkDetect.FromPath(Marshal.PtrToStringUTF8(SDL_GameControllerPathForIndex(index))); }
        catch (EntryPointNotFoundException) { _pathsBroken = true; return PadLink.Unknown; } // SDL older than 2.24
    }

    public void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs)
    {
        if (pad is < 0 or > 3 || _pads[pad] == IntPtr.Zero) return;
        uint ms = (uint)Math.Clamp(durationMs, 0, 10_000);
        SDL_GameControllerRumble(_pads[pad], U16(low), U16(high), ms);
        SDL_GameControllerRumbleTriggers(_pads[pad], U16(leftTrigger), U16(rightTrigger), ms); // impulse triggers where supported
    }

    /// <summary>SDL button/axis values -> wire state. Public for tests.</summary>
    /// <param name="b">SDL buttons A,B,X,Y,Back,Guide,Start,LStick,RStick,LShoulder,RShoulder,Up,Down,Left,Right.</param>
    public static GamepadState Map(byte index, ReadOnlySpan<bool> b, short lx, short ly, short rx, short ry, short lt, short rt)
    {
        var order = Order;
        var o = GamepadButtons.None;
        for (int k = 0; k < Math.Min(b.Length, order.Length); k++) if (b[k]) o |= order[k];
        // SDL sticks are Y-down; the wire format is Y-up. SDL triggers are 0..32767.
        return new GamepadState(index, o, Axis(lx), -Axis(ly), Axis(rx), -Axis(ry), Math.Clamp(lt / 32767f, 0, 1), Math.Clamp(rt / 32767f, 0, 1));
    }

    private static readonly GamepadButtons[] Order =
        {
            GamepadButtons.A, GamepadButtons.B, GamepadButtons.X, GamepadButtons.Y, GamepadButtons.View, GamepadButtons.Nexus,
            GamepadButtons.Menu, GamepadButtons.LeftThumb, GamepadButtons.RightThumb, GamepadButtons.LeftShoulder,
            GamepadButtons.RightShoulder, GamepadButtons.DPadUp, GamepadButtons.DPadDown, GamepadButtons.DPadLeft, GamepadButtons.DPadRight,
        };

    private static float Axis(short v) => Math.Max(-1f, v / 32767f);
    private static ushort U16(float v) => (ushort)(Math.Clamp(v, 0, 1) * 65535);

    public void Dispose()
    {
        for (int i = 0; i < 4; i++) if (_pads[i] != IntPtr.Zero) { SDL_GameControllerClose(_pads[i]); _pads[i] = IntPtr.Zero; _ids[i] = -1; }
        SDL_QuitSubSystem(InitJoystick | InitGameController);
    }
}
