using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>
/// A source of controller state. Implementations are polled from one dedicated high-priority thread,
/// so Poll must be cheap (microseconds) and must not allocate.
/// </summary>
public interface IGamepadBackend : IDisposable
{
    string Name { get; }
    int MaxPads { get; }

    /// <summary>Read every pad into <paramref name="states"/>; set <paramref name="connected"/>[i].</summary>
    void Poll(Span<GamepadState> states, Span<bool> connected);

    /// <summary>Rumble, all values 0..1. Triggers are ignored where the hardware has no trigger motors.</summary>
    void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs);

    /// <summary>Back paddles and gyro for a pad, read in the last <see cref="Poll"/> (none where the backend can't see them).</summary>
    PadExtras Extras(int pad) => default;

    /// <summary>Start reading the gyro (it costs a little battery on the controller, so only when gyro aim is on).</summary>
    void EnableGyro(bool on) { }

    /// <summary>Read the gyro and the accelerometer together, into <see cref="PadExtras.Motion"/> (a PlayStation stream's motion controls).</summary>
    void EnableMotion(bool on) { }

    /// <summary>
    /// Send a DualSense output effects block (<see cref="DualSenseReport.Size"/> bytes, see <see cref="DualSenseReport"/>):
    /// adaptive triggers, lights, mic light. False when the pad isn't a DualSense or the library can't (SDL before 2.0.16).
    /// </summary>
    bool SendDualSenseEffect(int pad, ReadOnlySpan<byte> effect) => false;

    /// <summary>The lightbar colour (DualSense, DualShock 4). False where there's none.</summary>
    bool SetLightbar(int pad, byte r, byte g, byte b) => false;
}

public static class GamepadBackends
{
    /// <summary>XInput on Windows (ROG Ally X built-in controller, Xbox pads); SDL2 elsewhere (macOS).</summary>
    /// <param name="needExtras">Gyro aim or paddle mapping is on: use SDL2, which reads DualSense / Switch Pro gyros and
    /// Elite / Edge paddles (XInput can't), if it's available.</param>
    public static IGamepadBackend CreateDefault(bool needExtras = false)
    {
        if (needExtras)
        {
            try { return new Sdl2Backend(); }
            catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException or EntryPointNotFoundException) { /* XInput below */ }
        }
        if (OperatingSystem.IsWindows())
        {
            XInputBackend? x = null;
            try { x = new XInputBackend(); }
            catch (DllNotFoundException) { /* fall through to SDL2 */ }
            if (x is not null)
            {
                // XInput can't see PlayStation or Switch controllers: SDL2 reads those alongside it.
                try { return new MixedBackend(x, new Sdl2Backend(skipXbox: true)); }
                catch (Exception ex) when (ex is DllNotFoundException or InvalidOperationException or EntryPointNotFoundException) { return x; }
            }
        }
        return new Sdl2Backend();
    }
}

/// <summary>
/// Windows: XInput pads (Xbox controllers, the ROG Ally's) plus SDL2's other controllers (DualSense, DualShock 4,
/// Switch Pro) as one set of up to four. XInput pads keep their own slot; the others take free slots and keep them
/// while they stay connected.
/// </summary>
public sealed class MixedBackend(IGamepadBackend xinput, IGamepadBackend other) : IGamepadBackend
{
    private readonly GamepadState[] _xs = new GamepadState[4], _os = new GamepadState[4];
    private readonly bool[] _xc = new bool[4], _oc = new bool[4];
    private readonly int[] _slotOf = { -1, -1, -1, -1 };          // other pad -> output slot
    private readonly int[] _owner = { -1, -1, -1, -1 };           // output slot -> other pad (-1: XInput or nothing)

    public string Name => $"{xinput.Name} + {other.Name}";
    public int MaxPads => 4;

    public void Poll(Span<GamepadState> states, Span<bool> connected)
    {
        xinput.Poll(_xs, _xc);
        other.Poll(_os, _oc);
        for (int i = 0; i < 4; i++)
        {
            connected[i] = _xc[i];
            _owner[i] = -1;
            if (_xc[i]) states[i] = _xs[i] with { Index = (byte)i };
        }
        for (int j = 0; j < 4; j++)
        {
            if (!_oc[j]) { _slotOf[j] = -1; continue; }
            int slot = _slotOf[j];
            if (slot < 0 || connected[slot]) slot = connected.IndexOf(false);
            if (slot < 0) { _slotOf[j] = -1; continue; }
            _slotOf[j] = slot;
            _owner[slot] = j;
            connected[slot] = true;
            states[slot] = _os[j] with { Index = (byte)slot };
        }
    }

    public void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs)
    {
        if (pad is < 0 or > 3) return;
        if (_owner[pad] is >= 0 and var j) other.Rumble(j, low, high, leftTrigger, rightTrigger, durationMs);
        else xinput.Rumble(pad, low, high, leftTrigger, rightTrigger, durationMs);
    }

    public PadExtras Extras(int pad) => pad is < 0 or > 3 ? default : _owner[pad] is >= 0 and var j ? other.Extras(j) : xinput.Extras(pad);
    public void EnableGyro(bool on) { xinput.EnableGyro(on); other.EnableGyro(on); }
    public void EnableMotion(bool on) { xinput.EnableMotion(on); other.EnableMotion(on); }

    // DualSense effects and lightbars go to whichever backend has that slot (an XInput pad has neither).
    public bool SendDualSenseEffect(int pad, ReadOnlySpan<byte> effect) =>
        pad is >= 0 and <= 3 && (_owner[pad] is >= 0 and var j ? other.SendDualSenseEffect(j, effect) : xinput.SendDualSenseEffect(pad, effect));
    public bool SetLightbar(int pad, byte r, byte g, byte b) =>
        pad is >= 0 and <= 3 && (_owner[pad] is >= 0 and var j ? other.SetLightbar(j, r, g, b) : xinput.SetLightbar(pad, r, g, b));
    public void Dispose() { xinput.Dispose(); other.Dispose(); }
}
