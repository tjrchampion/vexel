using System.Diagnostics;
using System.Runtime.InteropServices;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

public sealed record InputOptions
{
    /// <summary>How often the controller is read. 1000 Hz = at most 1 ms between a change and seeing it.</summary>
    public int PollHz { get; init; } = 1000;
    /// <summary>
    /// Resend the current state at least this often even if nothing changed. Kept short on purpose: the
    /// input channel is ordered and reliable, so if a packet is lost the console only notices (and asks
    /// for it again) when the next one arrives. A steady 8 ms stream means a loss is repaired within
    /// about one round trip instead of stalling input.
    /// </summary>
    public double HeartbeatMs { get; init; } = 8;
    /// <summary>Radial stick deadzone, 0..1. Small by default: games apply their own.</summary>
    public float StickDeadzone { get; init; } = 0.04f;
    public float TriggerDeadzone { get; init; } = 0.0f;
    /// <summary>Smallest axis movement that counts as a change (filters sensor noise, not intent).</summary>
    public float ChangeThreshold { get; init; } = 1f / 512;
    /// <summary>Extra copies of each change, a few ms apart (only useful on an unreliable channel; off by default).</summary>
    public int Redundancy { get; init; } = 0;
    public double RedundancyGapMs { get; init; } = 2;
    /// <summary>Hold View + Menu this long to press the Xbox button (for pads/handhelds where Guide isn't readable).</summary>
    public int NexusComboMs { get; init; } = 500;
    /// <summary>Spin for the last fraction of each millisecond for precise timing (costs a little CPU/battery).</summary>
    public bool PreciseTiming { get; init; } = true;
    /// <summary>Button remapping (and paddles) applied before anything else.</summary>
    public ControllerMapping Mapping { get; init; } = ControllerMapping.None;
    /// <summary>Gyro aiming onto the right stick (null = off).</summary>
    public GyroAim? Gyro { get; init; }
    /// <summary>Gyro only while this button (or PaddleN) is held; "" = always.</summary>
    public string GyroHold { get; init; } = "";
    /// <summary>Keyboard and mouse as a virtual controller (its Mode decides when; null = off).</summary>
    public KeyboardMouseInput? KeyboardMouse { get; init; }
    /// <summary>Microphone button (Xbox button or PaddleN; "" = none): reported through <see cref="InputPump.MicButtonChanged"/>, never sent to the game.</summary>
    public string MicButton { get; init; } = "";
    /// <summary>Turbo and toggle buttons, applied last (after remapping and keyboard and mouse).</summary>
    public ButtonModes Modes { get; init; } = ButtonModes.None;
    /// <summary>Turbo presses a second (2 to 20).</summary>
    public double TurboRate { get; init; } = ButtonModes.DefaultRate;
    /// <summary>Stick deadzones and curves, trigger deadzones and hair trigger (null: <see cref="StickDeadzone"/> and <see cref="TriggerDeadzone"/>, plain).</summary>
    public StickTuning? Sticks { get; init; }
    /// <summary>Macros: a trigger plays a short sequence into the controller stream (after turbo and toggle).</summary>
    public MacroSet Macros { get; init; } = MacroSet.None;
    /// <summary>On-screen touch controls as a virtual controller (null = none; its Mode decides when).</summary>
    public TouchControls? Touch { get; init; }
}

/// <summary>Live numbers for the overlay and session log.</summary>
public readonly record struct InputStats(
    long Sends, long Changes, double DetectToSendP50Us, double DetectToSendP99Us,
    double PollHzActual, double WorstPollGapMs, int PadsConnected);

/// <summary>
/// The controller loop. Runs on its own highest-priority thread, reads the controller up to 1000 times
/// a second, and sends a packet the moment anything changes: no fixed send tick, no batching, no
/// waiting for a video frame. Typical cost from "change seen" to "packet handed to the network" is
/// tens of microseconds.
/// </summary>
public sealed partial class InputPump : IDisposable
{
    private readonly IGamepadBackend _backend;
    private readonly InputOptions _o;
    private readonly Action<GamepadState[]> _send;
    private readonly Action<int, bool>? _padChanged;
    private readonly Stopwatch _sw = Stopwatch.StartNew();

    private readonly GamepadState[] _raw = new GamepadState[4];
    private readonly bool[] _conn = new bool[4];
    private readonly bool[] _prevConn = new bool[4];
    private readonly GamepadState[] _sent = new GamepadState[4];
    private readonly double[] _comboSince = { double.NaN, double.NaN, double.NaN, double.NaN };

    private double _lastSendMs = double.NegativeInfinity;
    private int _repeatsLeft;
    private double _nextRepeatMs;
    private long _sends, _changes;

    private readonly double[] _lat = new double[2048];
    private int _latN;
    private double _lastStepMs = double.NaN, _worstGapMs;
    private long _steps;
    private double _statsSinceMs;
    private readonly object _statLock = new();

    private Thread? _thread;
    private volatile bool _running;

    public InputPump(IGamepadBackend backend, InputOptions options, Action<GamepadState[]> send, Action<int, bool>? padChanged = null)
    {
        _backend = backend;
        _o = options;
        _send = send;
        _padChanged = padChanged;
        _setup = new Setup(options.Mapping, options.Gyro, options.GyroHold, options.Modes, options.TurboRate,
            options.Sticks ?? StickTuning.Plain(options.StickDeadzone, options.TriggerDeadzone), options.Macros);
        _mic = MicTrigger.Parse(options.MicButton);
        if (options.KeyboardMouse is { } km) _keyDown = km.IsKeyDown;
        if (options.Gyro is not null) backend.EnableGyro(true);
    }

    // The live controller setup (swapped whole when the game changes; read once per pad per poll).
    private sealed record Setup(ControllerMapping Mapping, GyroAim? Gyro, string GyroHold, ButtonModes Modes, double TurboRate, StickTuning Sticks, MacroSet Macros);
    private volatile Setup _setup;

    /// <summary>
    /// Switch the button layout, gyro and turbo/toggle buttons now (another game started, or the settings changed).
    /// Latched toggles let go: they belonged to the old layout.
    /// </summary>
    public void SetController(ControllerMapping mapping, GyroAim? gyro, string gyroHold, ButtonModes? modes = null, double turboRate = ButtonModes.DefaultRate)
    {
        if (gyro is not null) _backend.EnableGyro(true);
        var cur = _setup;
        _setup = new Setup(mapping, gyro, gyroHold, modes ?? ButtonModes.None, turboRate, cur.Sticks, cur.Macros);
    }

    /// <summary>Switch the stick and trigger feel and the macros now (a playing macro stops: it belonged to the old setup).</summary>
    public void SetExtras(StickTuning sticks, MacroSet macros)
    {
        var cur = _setup;
        _setup = cur with { Sticks = sticks, Macros = macros };
    }

    /// <summary>True while something else has the controller (the stream menu): turbo and toggle pass the real buttons through and keep their latches.</summary>
    public Func<bool>? ModesPaused { get; set; }
    // Turbo/toggle state per pad, and the setup it belongs to (a new setup starts clean).
    private readonly ButtonModes.State[] _modeState = new ButtonModes.State[8];
    private readonly ButtonModes?[] _modeSetup = new ButtonModes?[8];

    /// <summary>The microphone button went down (true) or up (false) on any pad. Raised on the input thread.</summary>
    public Action<bool>? MicButtonChanged { get; set; }
    private volatile object _mic = MicTrigger.None; // boxed: swapped whole, read once a poll
    /// <summary>A handheld's own back buttons (bit 0: paddle 1), added to the first controller's paddles.</summary>
    public Func<byte>? BackPaddles { get; set; }
    private readonly bool[] _micHeld = new bool[8];
    private bool _micAny;

    /// <summary>A DualSense's mute button went down (true) or up (false) on any pad. Raised on the input thread; never sent to the game.</summary>
    public Action<bool>? MuteButtonChanged { get; set; }
    private readonly bool[] _muteHeld = new bool[8];
    private bool _muteAny;

    /// <summary>Change the microphone button (settings changed).</summary>
    public void SetMicButton(string name) => _mic = MicTrigger.Parse(name);

    public double NowMs => _sw.Elapsed.TotalMilliseconds;
    public IGamepadBackend Backend => _backend;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "xstream-input", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public void Stop()
    {
        ClearRemotePads();
        if (!_running) return;
        _running = false;
        _thread?.Join(500);
        // Never leave a button or stick held on the console (and no toggle stays latched for next time).
        Array.Clear(_modeState);
        Array.Clear(_macroState);
        var neutral = Enumerable.Range(0, 4).Where(i => _prevConn[i]).Select(i => new GamepadState((byte)i, 0, 0, 0, 0, 0, 0, 0)).ToArray();
        if (neutral.Length > 0) _send(neutral);
    }

    private void Loop()
    {
        bool win = OperatingSystem.IsWindows();
        if (win) TimeBeginPeriod(1);
        using var _games = XStream.Core.Native.WindowsStreaming.GameThread(); // MMCSS on Windows, P-cores on macOS
        try
        {
            double period = 1000.0 / Math.Clamp(_o.PollHz, 60, 8000);
            double next = NowMs;
            while (_running)
            {
                Step(NowMs);
                next += period;
                double now = NowMs;
                if (now - next > period * 5) next = now; // fell behind (sleep/suspend): don't burst
                while (true)
                {
                    double remaining = next - NowMs;
                    if (remaining <= 0) break;
                    if (remaining > 1.5 || !_o.PreciseTiming) Thread.Sleep(1);
                    else Thread.SpinWait(40);
                }
            }
        }
        finally { if (win) TimeEndPeriod(1); }
    }

    /// <summary>One poll-and-maybe-send iteration. Public so tests can drive time.</summary>
    public void Step(double nowMs)
    {
        if (!double.IsNaN(_lastStepMs)) _worstGapMs = Math.Max(_worstGapMs, nowMs - _lastStepMs);
        _lastStepMs = nowMs;
        _steps++;

        _backend.Poll(_raw, _conn);
        bool realPad = Array.IndexOf(_conn, true) >= 0;
        MixKeyboardMouse(nowMs);
        MixTouch(realPad);
        int remote = MixRemote(); // Play together: guests' controllers (see InputPump.Remote.cs)
        long t0 = Stopwatch.GetTimestamp();

        bool changed = false;
        int count = 0;
        for (int i = 0; i < 4; i++)
        {
            if (_conn[i] != _prevConn[i])
            {
                changed = true;
                if (!_conn[i]) _send(new[] { new GamepadState((byte)i, 0, 0, 0, 0, 0, 0, 0) }); // release everything first
                _prevConn[i] = _conn[i];
                _padChanged?.Invoke(i, _conn[i]);
                if (!_conn[i]) { _sent[i] = default; _modeState[i].Clear(); _macroState[i].Clear(); continue; }
            }
            if (!_conn[i]) continue;
            count++;
            var s = (remote & (1 << i)) != 0 ? _raw[i] : Process(_raw[i], (byte)i, nowMs);
            if (Differs(s, _sent[i])) { changed = true; _sent[i] = s; }
        }

        bool send = false;
        if (changed && count > 0)
        {
            send = true;
            _changes++;
            _repeatsLeft = _o.Redundancy;
            _nextRepeatMs = nowMs + _o.RedundancyGapMs;
        }
        else if (_repeatsLeft > 0 && nowMs >= _nextRepeatMs)
        {
            send = true;
            _repeatsLeft--;
            _nextRepeatMs = nowMs + _o.RedundancyGapMs;
        }
        else if (count > 0 && nowMs - _lastSendMs >= _o.HeartbeatMs) send = true;

        // No controller connected: the console ends remote play after about a minute without input (measured: 58 s).
        // Keep the session alive with an idle controller (nothing pressed) a few times a second, so it survives
        // starting a stream before the controller is on, or just watching.
        if (!send && count == 0 && nowMs - _lastSendMs >= IdleKeepaliveMs)
        {
            _send(IdlePad);
            _lastSendMs = nowMs;
            return;
        }

        if (!send) return;
        var frame = new GamepadState[count];
        for (int i = 0, k = 0; i < 4; i++) if (_conn[i]) frame[k++] = _sent[i];
        _send(frame);
        _sends++;
        _lastSendMs = nowMs;
        if (changed)
        {
            double us = (Stopwatch.GetTimestamp() - t0) * 1_000_000.0 / Stopwatch.Frequency;
            lock (_statLock) { _lat[_latN++ % _lat.Length] = us; }
        }
    }

    /// <summary>How often an idle controller is sent while none is connected (keeps the console's session alive).</summary>
    public const double IdleKeepaliveMs = 250;
    private static readonly GamepadState[] IdlePad = [new GamepadState(0, GamepadButtons.None, 0, 0, 0, 0, 0, 0)];

    private GamepadState Process(in GamepadState r, byte index, double nowMs)
    {
        var setup = _setup;
        // Deadzones and curves first, so gyro, keyboard and mouse add to the stick the player actually meant.
        var tuned = setup.Sticks.Apply(r);
        float lx = tuned.LeftX, ly = tuned.LeftY, rx = tuned.RightX, ry = tuned.RightY, lt = tuned.LeftTrigger, rt = tuned.RightTrigger;
        var b = r.Buttons;
        var extras = _backend.Extras(index);
        bool paused = ModesPaused?.Invoke() ?? false;
        byte paddles = extras.Paddles;
        if (setup.Gyro is { } gyro && extras.HasGyro && (setup.GyroHold.Length == 0 || ControllerMapping.Held(setup.GyroHold, b, extras.Paddles)))
            (rx, ry) = GyroAim.Combine(rx, ry, gyro.Stick(extras.GyroPitch, extras.GyroYaw));
        if (BackPaddles is { } back && Array.IndexOf(_conn, true) == index) paddles |= back();
        if (_mic is MicTrigger { IsEmpty: false } mic)
        {
            // The mic button talks to Vexel, not the game: read it before remapping and take it out (a combo's buttons stay).
            bool held = mic.Held(r, paddles, _keyDown);
            if (mic.IsSingle)
            {
                b &= ~mic.Buttons;
                paddles &= (byte)~mic.Paddles;
                if (mic.LT) lt = 0;
                if (mic.RT) rt = 0;
            }
            if (index < _micHeld.Length) _micHeld[index] = held;
            bool any = false;
            foreach (var h in _micHeld) any |= h;
            if (any != _micAny) { _micAny = any; MicButtonChanged?.Invoke(any); }
        }
        if (index < _muteHeld.Length && _muteHeld[index] != extras.MuteButton)
        {
            _muteHeld[index] = extras.MuteButton;
            bool any = false;
            foreach (var h in _muteHeld) any |= h;
            if (any != _muteAny) { _muteAny = any; MuteButtonChanged?.Invoke(any); }
        }
        // Macro triggers are the buttons as pressed (before remapping); a single-button trigger is taken out here.
        bool macros = !setup.Macros.IsEmpty && index < _macroState.Length;
        if (macros)
        {
            ref var mst = ref _macroState[index];
            if (!ReferenceEquals(_macroSetup[index], setup.Macros)) { mst.Clear(); _macroSetup[index] = setup.Macros; }
            setup.Macros.Detect(ref b, ref paddles, _keyDown, ref mst, nowMs, paused);
        }
        if (!setup.Mapping.IsIdentity) b = setup.Mapping.Apply(b, paddles);

        const GamepadButtons combo = GamepadButtons.View | GamepadButtons.Menu;
        if ((b & combo) == combo && _o.NexusComboMs > 0)
        {
            if (double.IsNaN(_comboSince[index])) _comboSince[index] = nowMs;
            if (nowMs - _comboSince[index] >= _o.NexusComboMs) b = (b & ~combo) | GamepadButtons.Nexus;
        }
        else _comboSince[index] = double.NaN;

        var state = new GamepadState(index, b, lx, ly, rx, ry, lt, rt);
        // Keyboard and mouse go in after the pad's deadzones and remapping: they have their own layout and anti-deadzone.
        if (index == _kbmPad) state = KeyboardMouseInput.Merge(state, _kbm);
        // Turbo and toggle last, so they act on what the console would get: remapped buttons, paddles and keys alike.
        if (index >= _modeState.Length) return state;
        ref var ms = ref _modeState[index];
        if (!ReferenceEquals(_modeSetup[index], setup.Modes)) { ms.Clear(); _modeSetup[index] = setup.Modes; }
        if (!setup.Modes.IsEmpty) state = setup.Modes.Apply(state, ref ms, nowMs, setup.TurboRate, paused);
        // Macros on top of everything, so their timing is exactly as recorded (turbo doesn't chop them up).
        return macros ? setup.Macros.Play(state, ref _macroState[index], nowMs) : state;
    }

    // Macro playback per pad, and the macros it belongs to (new macros start clean).
    private readonly MacroSet.State[] _macroState = new MacroSet.State[8];
    private readonly MacroSet?[] _macroSetup = new MacroSet?[8];
    private Func<int, bool>? _keyDown;

    /// <summary>
    /// On-screen touch controls as a controller: merged into the first connected pad, or pad 0 when there's none.
    /// The controls decide for themselves when they're showing (Auto hides them while a real controller is connected).
    /// </summary>
    private void MixTouch(bool realPad)
    {
        if (_o.Touch is not { } t) return;
        t.RealPad = realPad;
        if (!t.Engaged) return;
        var s = t.Read();
        int first = Array.IndexOf(_conn, true);
        if (first < 0) { _conn[0] = true; _raw[0] = s; }
        else _raw[first] = KeyboardMouseInput.Merge(_raw[first], s with { Index = (byte)first });
    }

    private int _kbmPad = -1;
    private GamepadState _kbm;

    /// <summary>
    /// Keyboard and mouse as a controller: On merges it into the first connected pad (or is pad 0 when there's none);
    /// Auto only while no real pad is connected, so plugging one in hands over without the console seeing a change.
    /// </summary>
    private void MixKeyboardMouse(double nowMs)
    {
        _kbmPad = -1;
        if (_o.KeyboardMouse is not { } km) return;
        int first = Array.IndexOf(_conn, true);
        bool on = km.Mode == KeyboardMouseMode.On || (km.Mode == KeyboardMouseMode.Auto && first < 0);
        km.Active = on;
        if (!on) return;
        _kbm = km.Read(nowMs);
        _kbmPad = first < 0 ? 0 : first;
        if (first < 0) { _conn[0] = true; _raw[0] = default; }
    }

    private bool Differs(in GamepadState a, in GamepadState b)
    {
        float t = _o.ChangeThreshold;
        return a.Buttons != b.Buttons
            || Math.Abs(a.LeftX - b.LeftX) > t || Math.Abs(a.LeftY - b.LeftY) > t
            || Math.Abs(a.RightX - b.RightX) > t || Math.Abs(a.RightY - b.RightY) > t
            || Math.Abs(a.LeftTrigger - b.LeftTrigger) > t || Math.Abs(a.RightTrigger - b.RightTrigger) > t
            // returning exactly to rest must always be sent, however small the step
            || (a.LeftX == 0 && a.LeftY == 0) != (b.LeftX == 0 && b.LeftY == 0)
            || (a.RightX == 0 && a.RightY == 0) != (b.RightX == 0 && b.RightY == 0)
            || (a.LeftTrigger == 0) != (b.LeftTrigger == 0) || (a.RightTrigger == 0) != (b.RightTrigger == 0);
    }

    /// <summary>Radial deadzone with rescale, so movement starts smoothly from the edge of the deadzone.</summary>
    public static (float x, float y) Radial(float x, float y, float dz)
    {
        float mag = MathF.Sqrt(x * x + y * y);
        if (mag <= dz || mag == 0) return (0, 0);
        float scaled = Math.Min(1, (mag - dz) / (1 - dz));
        return (x / mag * scaled, y / mag * scaled);
    }

    private static float Linear(float v, float dz) => v <= dz ? 0 : Math.Min(1, (v - dz) / (1 - dz));

    public InputStats Stats()
    {
        double[] lat;
        lock (_statLock) lat = _lat.Take(Math.Min(_latN, _lat.Length)).OrderBy(x => x).ToArray();
        double now = NowMs, hz = now > _statsSinceMs ? _steps * 1000 / (now - _statsSinceMs) : 0;
        var s = new InputStats(_sends, _changes,
            lat.Length > 0 ? lat[lat.Length / 2] : 0, lat.Length > 0 ? lat[(int)(lat.Length * 0.99)] : 0,
            hz, _worstGapMs, _prevConn.Count(c => c));
        return s;
    }

    /// <summary>Restart the rate/gap window (call once a second from the overlay).</summary>
    public void ResetWindow()
    {
        _steps = 0;
        _statsSinceMs = NowMs;
        _worstGapMs = 0;
    }

    public void Dispose() { Stop(); _backend.Dispose(); }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint ms);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint ms);
}
