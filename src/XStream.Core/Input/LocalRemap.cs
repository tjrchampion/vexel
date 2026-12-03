using XStream.Core.Config;
using XStream.Core.Handheld;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>
/// A game's own controller layout, for games on this computer. Three ways, the simplest that can do what's asked:
/// a ROG Ally's buttons are changed in its controller itself (no driver); on Linux the controller is held and a virtual one
/// stands in; on Windows the same, with ViGEmBus and HidHide if you've installed them. Not on a Mac.
/// </summary>
public sealed class LocalRemap : IDisposable
{
    private InputPump? _pump;
    private IVirtualPad? _pad;
    private bool _ally;
    private GamepadState _neutral;
    private volatile bool _paused;
    private readonly Action<string>? _log;
    public LocalRemap(Action<string>? log = null) => _log = log;

    /// <summary>The layout that's on now, by game (null: none).</summary>
    public string? Current { get; private set; }

    /// <summary>Why a layout can't be used for games here, and what would make it work (null: it can).</summary>
    public static string? Unavailable(ControllerProfile? p = null)
    {
        if (p is not null && AllyRemap.Can(p)) return null;
        if (OperatingSystem.IsMacOS()) return "macOS doesn't let apps change the controller for other games. Layouts work in streams.";
        if (OperatingSystem.IsLinux()) return UinputPad.Available ? null : "Needs permission to make a virtual controller (/dev/uinput). Installing Steam gives it; in Game Mode, use Steam's own controller settings.";
        if (!ViGEmPad.Installed || HidHide.Tool is null)
            return (AllyRemap.Supported ? "Buttons alone work on this ROG Ally. Sticks, turbo, macros and gyro need " : "Needs ")
                 + (ViGEmPad.Installed ? "HidHide" : HidHide.Tool is not null ? "ViGEmBus" : "two free drivers, ViGEmBus and HidHide") + " (github.com/nefarius).";
        return null;
    }

    /// <summary>Something to change (a layout of its own that isn't the plain controller).</summary>
    public static bool Wanted(ControllerProfile? p) => p is not null && (p.HasOwnLayout && (p.ButtonMapping.Length > 0 || p.GyroAim || (p.ButtonModes ?? "").Length > 0)
        || (p.StickTuning ?? "").Length > 0 || (p.Macros ?? "").Length > 0);

    /// <summary>Puts a game's layout on (before it starts, where possible). Null when it worked. Off the UI thread.</summary>
    public string? Start(string key, ControllerProfile p)
    {
        if (Current == key && _pump is not null) { Set(p); return null; }
        Stop();
        try
        {
            if (AllyRemap.Can(p))
            {
                _mapping = p.ButtonMapping;
                if (AllyHid.Write(AllyRemap.Packets(_plain ? "" : p.ButtonMapping), "the layout") is { } no) return no;
                _ally = true;
                Current = key;
                _log?.Invoke("Layout: " + key + " in the controller");
                return null;
            }
            if (Unavailable(p) is { } why) return why;
            IGamepadBackend backend;
            if (OperatingSystem.IsLinux())
            {
                var held = new GrabbedPads();
                if (!held.Any) { held.Dispose(); return "No controller found"; }
                backend = held;
                _pad = new UinputPad();
            }
            else
            {
                if (HidHide.Hide() is { } hidden) return hidden;
                var pad = new ViGEmPad();
                _pad = pad;
                IGamepadBackend own = new WithoutSlot(new XInputBackend(), pad.Slot);
                try { own = new MixedBackend(own, new Sdl2Backend(skipXbox: true)); }
                catch (Exception e) when (e is DllNotFoundException or InvalidOperationException or EntryPointNotFoundException) { }
                backend = own;
            }
            var sink = _pad;
            int first = 0;
            _pump = new InputPump(backend, new InputOptions { NexusComboMs = 0, PollHz = 500 }, frame =>
            {
                if (frame.Length == 0) return;
                first = frame[0].Index;
                sink.Send(_paused ? _neutral : frame[0]);
            });
            sink.Rumble = (low, high) => backend.Rumble(first, low, high, 0, 0, 2000);
            Set(p);
            _pump.Start();
            Current = key;
            _log?.Invoke($"Layout: {key} on a virtual controller ({p.Summary})");
            return null;
        }
        catch (Exception e) when (e is not OutOfMemoryException) { _log?.Invoke("Layout: " + e.Message); Stop(); return e.Message; }
    }

    private void Set(ControllerProfile p)
    {
        _pump?.SetController(ControllerMapping.Parse(p.ButtonMapping), p.GyroAim ? new GyroAim(p.GyroSensitivity) : null, p.GyroHoldButton, ButtonModes.Parse(p.ButtonModes), p.TurboRate ?? ButtonModes.DefaultRate);
        _pump?.SetExtras(StickTuning.Parse(p.StickTuning), MacroSet.Parse(p.Macros));
    }

    /// <summary>Vexel's menu is over the game: it gets nothing meanwhile.</summary>
    public bool Paused { get => _paused; set { if (_paused == value) return; _paused = value; if (value) _pad?.Send(_neutral); } }

    private bool _plain;
    private string _mapping = "";
    /// <summary>A ROG Ally: its own usual buttons for now, and the layout again after.</summary>
    public void Plain(bool on)
    {
        if (on == _plain) return;
        _plain = on;
        if (_ally) AllyHid.Write(AllyRemap.Packets(on ? "" : _mapping), on ? "the usual layout" : "the layout");
    }

    /// <summary>Everything as it was.</summary>
    public void Stop()
    {
        bool hid = _pad is ViGEmPad;
        _pump?.Dispose();
        _pump = null;
        _pad?.Dispose();
        _pad = null;
        if (hid || OperatingSystem.IsWindows()) try { HidHide.Show(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log?.Invoke("Layout: " + e.Message); }
        if (_ally) { AllyHid.Write(AllyRemap.Packets(""), "the usual layout"); _ally = false; }
        Current = null;
    }

    public void Dispose() => Stop();
}

/// <summary>
/// A ROG Ally's buttons, changed in its own controller: pairs of buttons, each told which controller button to be (or
/// none). M1 and M2 are paddles 1 and 2. The values are those Handheld Companion sends (and puts back).
/// </summary>
public static class AllyRemap
{
    public static bool Supported => HandheldDevice.Current?.Maker == HandheldMaker.Asus && !OperatingSystem.IsMacOS();

    /// <summary>Only buttons are changed (the controller can't do sticks, turbo, macros or gyro itself).</summary>
    public static bool Can(ControllerProfile p) => Supported && p.HasOwnLayout && p.ButtonMapping.Length > 0 && !p.GyroAim && string.IsNullOrEmpty(p.ButtonModes) && string.IsNullOrEmpty(p.StickTuning) && string.IsNullOrEmpty(p.Macros);

    private static readonly (byte Pair, string First, string Second, byte[] Usual)[] Pairs =
    [
        (1, "DPadUp", "DPadDown", [0x01, 0x09, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0, 0, 0x19, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0, 0, 0, 0, 0x03, 0x8C, 0x88, 0x76]),
        (2, "DPadLeft", "DPadRight", [0x01, 0x0B, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0, 0, 0, 0, 0x02, 0x82, 0x23, 0, 0, 0, 0x01, 0x0C, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0, 0, 0, 0, 0x02, 0x82, 0x0D]),
        (3, "LeftThumb", "RightThumb", [0x01, 0x07, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x08]),
        (4, "LeftShoulder", "RightShoulder", [0x01, 0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x06]),
        (5, "A", "B", [0x01, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0, 0, 0x16, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0, 0, 0, 0x02, 0x82, 0x31]),
        (6, "X", "Y", [0x01, 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x04, 0, 0, 0, 0, 0x02, 0x82, 0x4D, 0, 0, 0, 0x01, 0x04, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x05, 0, 0, 0x1E]),
        (7, "View", "Menu", [0x01, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x01, 0x12]),
        (8, "Paddle1", "Paddle2", [0x02, 0, 0x8E, 0, 0, 0, 0, 0, 0, 0, 0, 0x02, 0, 0x8E, 0, 0, 0, 0, 0, 0, 0, 0, 0x02, 0, 0x8F]),
    ];

    private static byte Code(string target) => target switch
    {
        "A" => 1, "B" => 2, "X" => 3, "Y" => 4, "LeftShoulder" => 5, "RightShoulder" => 6, "LeftThumb" => 7, "RightThumb" => 8, "DPadUp" => 9, "DPadDown" => 0x0A, "DPadLeft" => 0x0B, "DPadRight" => 0x0C,
        "View" => 0x11, "Menu" => 0x12, "Nexus" => 0x13, _ => 0,
    };

    /// <summary>Every pair, with these changes ("" : all as usual), then the commit. Public for tests.</summary>
    public static IReadOnlyList<byte[]> Packets(string mapping)
    {
        var change = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in mapping.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Split('=', 2, StringSplitOptions.TrimEntries) is [var from, var to])
                change[Name(from)] = Name(to);
        var list = new List<byte[]> { AllyHid.Report(0x5A, 0xD1, 0x01, 0x01, 0x01) };
        foreach (var (pair, a, b, usual) in Pairs)
        {
            var r = AllyHid.Report(0x5A, 0xD1, 0x02, pair, 0x2C);
            usual.CopyTo(r, 5);
            Put(r.AsSpan(5, 11), a);
            Put(r.AsSpan(27, 11), b);
            list.Add(r);
        }
        list.Add(AllyHid.Report(0x5A, 0xD1, 0x0F, 0x20));
        return list;

        void Put(Span<byte> block, string button)
        {
            if (!change.TryGetValue(button, out var to)) return;
            block.Clear();
            if (Code(to) is var c and > 0) { block[0] = 1; block[1] = c; }
        }
    }

    private static string Name(string n) => ControllerMapping.IsButton(n, out var b) ? b.ToString() : n;
}
