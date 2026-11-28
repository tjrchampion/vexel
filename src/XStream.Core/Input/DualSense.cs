using System.Buffers.Binary;

namespace XStream.Core.Input;

/// <summary>The lightbar on a PlayStation controller during a stream.</summary>
public enum DualSenseLightbar { GameColour, VexelGreen, Off }

/// <summary>
/// DualSense features (Mapping page, "DualSense"). Defaults: everything on, the lightbar in the game's colour.
/// </summary>
public sealed record DualSenseSettings
{
    /// <summary>PlayStation streams: the game's adaptive trigger effects on a DualSense.</summary>
    public bool AdaptiveTriggers { get; init; } = true;
    /// <summary>Xbox, cloud and PC streams: the game's impulse-trigger rumble as a DualSense trigger vibration (off by
    /// default, like Xbox trigger rumble: racing games buzz constantly).</summary>
    public bool TriggerRumble { get; init; }
    /// <summary>Xbox, cloud and PC streams: a light resistance in the triggers (off by default).</summary>
    public bool TriggerResistance { get; init; }
    /// <summary>PlayStation streams: the console's HD haptics through a DualSense on a USB cable (plain rumble otherwise).</summary>
    public bool Haptics { get; init; } = true;
    public DualSenseLightbar Lightbar { get; init; } = DualSenseLightbar.GameColour;
    /// <summary>PC streams: the touchpad moves the mouse (click: left, two-finger click: right, two fingers: scroll).</summary>
    public bool TouchpadMouse { get; init; } = true;
    /// <summary>The mute button turns the microphone on and off, and a DualSense's own mic is used when no other is chosen.</summary>
    public bool Microphone { get; init; } = true;
}

/// <summary>One adaptive trigger effect: the mode byte and its ten parameter bytes, as a DualSense takes them.</summary>
public readonly record struct TriggerEffect(byte Mode, ulong Lo, ushort Hi)
{
    public const byte ModeOff = 0x05, ModeFeedback = 0x21, ModeVibration = 0x26;
    public static TriggerEffect Off => new(ModeOff, 0, 0);

    /// <summary>From a mode and up to ten parameter bytes (the console's own form).</summary>
    public static TriggerEffect From(byte mode, ReadOnlySpan<byte> p)
    {
        Span<byte> b = stackalloc byte[10];
        b.Clear();
        p[..Math.Min(10, p.Length)].CopyTo(b);
        return new TriggerEffect(mode, BinaryPrimitives.ReadUInt64LittleEndian(b), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
    }

    public void Params(Span<byte> ten)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(ten, Lo);
        BinaryPrimitives.WriteUInt16LittleEndian(ten[8..], Hi);
    }

    public bool IsOff => Mode == ModeOff || Mode == 0;
}

/// <summary>
/// Trigger effects: the console's passed through as they come, and the ones Vexel makes for Xbox and PC games.
/// The trigger's travel is ten zones (0 at rest, 9 fully pressed); strengths and amplitudes are 1..8.
/// </summary>
public static class DualSenseTriggers
{
    /// <summary>What a PlayStation game sent (mode and ten bytes). Mode 0 (nothing set) is off.</summary>
    public static TriggerEffect FromConsole(byte mode, ReadOnlySpan<byte> data) => mode == 0 ? TriggerEffect.Off : TriggerEffect.From(mode, data);

    /// <summary>Resistance from <paramref name="startZone"/> to the end of the travel.</summary>
    public static TriggerEffect Feedback(int startZone, int strength) => Zones(TriggerEffect.ModeFeedback, startZone, strength, 0);

    /// <summary>A vibration of <paramref name="amplitude"/> at <paramref name="frequencyHz"/>, from <paramref name="startZone"/> on.</summary>
    public static TriggerEffect Vibration(int startZone, int amplitude, int frequencyHz) =>
        frequencyHz <= 0 ? TriggerEffect.Off : Zones(TriggerEffect.ModeVibration, startZone, amplitude, (byte)Math.Clamp(frequencyHz, 1, 255));

    private static TriggerEffect Zones(byte mode, int startZone, int level, byte frequency)
    {
        if (level <= 0 || startZone is < 0 or > 9) return TriggerEffect.Off;
        uint strengths = 0; ushort active = 0;
        uint v = (uint)(Math.Min(level, 8) - 1) & 7;
        for (int z = startZone; z < 10; z++) { strengths |= v << (3 * z); active |= (ushort)(1 << z); }
        Span<byte> p = stackalloc byte[10];
        p.Clear();
        BinaryPrimitives.WriteUInt16LittleEndian(p, active);
        BinaryPrimitives.WriteUInt32LittleEndian(p[2..], strengths);
        p[8] = frequency;
        return TriggerEffect.From(mode, p);
    }

    /// <summary>The vibration's frequency for an Xbox impulse trigger: a firm buzz like the Xbox controller's trigger motors.</summary>
    public const int ImpulseHz = 60;
    /// <summary>The "trigger resistance" feel: light, from a third of the way down.</summary>
    public static TriggerEffect Resistance => Feedback(3, 2);

    /// <summary>
    /// An Xbox game's impulse-trigger rumble (0..1) as a DualSense trigger effect: a vibration whose amplitude follows
    /// the strength (eight steps), or the resistance feel (or nothing) when it's still.
    /// </summary>
    public static TriggerEffect FromImpulse(float strength, bool resistance)
    {
        if (!(strength > 0.02f)) return resistance ? Resistance : TriggerEffect.Off;
        int amp = Math.Clamp((int)MathF.Ceiling(Math.Min(strength, 1) * 8), 1, 8);
        return Vibration(resistance ? 3 : 0, amp, ImpulseHz);
    }
}

/// <summary>
/// The DualSense output effects block: the 47 bytes after the report ID of USB output report 0x02 (Bluetooth adds its
/// own header and checksum; SDL_GameControllerSendEffect takes this block and does that). Each block only changes what
/// its flags say, so one for the triggers leaves the lights alone.
/// </summary>
public static class DualSenseReport
{
    public const int Size = 47;
    // Byte 0 (flags 0) and byte 1 (flags 1): which parts of the block apply.
    public const byte Flag0RightTrigger = 0x04, Flag0LeftTrigger = 0x08;
    public const byte Flag1MicLed = 0x01, Flag1Lightbar = 0x04, Flag1PlayerLeds = 0x10, Flag1MotorPower = 0x40;
    public const int MicLedAt = 8, RightTriggerAt = 10, LeftTriggerAt = 21, MotorPowerAt = 36, PlayerLedsAt = 43, LightbarAt = 44;

    /// <summary>
    /// Both triggers. <paramref name="reduction"/> 0..7 weakens them (12.5% a step: the console's "trigger effect
    /// intensity" setting); <paramref name="rumbleReduction"/> the same for the motors, which share the byte.
    /// </summary>
    public static byte[] Triggers(in TriggerEffect left, in TriggerEffect right, int reduction = 0, int rumbleReduction = 0)
    {
        var b = new byte[Size];
        b[0] = Flag0LeftTrigger | Flag0RightTrigger;
        b[1] = Flag1MotorPower;
        b[RightTriggerAt] = right.Mode == 0 ? TriggerEffect.ModeOff : right.Mode;
        right.Params(b.AsSpan(RightTriggerAt + 1, 10));
        b[LeftTriggerAt] = left.Mode == 0 ? TriggerEffect.ModeOff : left.Mode;
        left.Params(b.AsSpan(LeftTriggerAt + 1, 10));
        b[MotorPowerAt] = (byte)((Math.Clamp(reduction, 0, 7) << 4) | Math.Clamp(rumbleReduction, 0, 7));
        return b;
    }

    public static byte[] Lightbar(byte r, byte g, byte bl)
    {
        var b = new byte[Size];
        b[1] = Flag1Lightbar;
        b[LightbarAt] = r; b[LightbarAt + 1] = g; b[LightbarAt + 2] = bl;
        return b;
    }

    /// <summary>The five player lights for player 1..5 as the console lights them (centre; two; three; four; all); 0 = off.</summary>
    public static byte PlayerPattern(int player) => player switch
    {
        1 => 0x04, 2 => 0x0A, 3 => 0x15, 4 => 0x1B, >= 5 => 0x1F, _ => 0x00,
    };

    public static byte[] PlayerLeds(int player)
    {
        var b = new byte[Size];
        b[1] = Flag1PlayerLeds;
        b[PlayerLedsAt] = PlayerPattern(player);
        return b;
    }

    /// <summary>The orange light on the mute button: lit while the microphone is muted.</summary>
    public static byte[] MicLed(bool lit)
    {
        var b = new byte[Size];
        b[1] = Flag1MicLed;
        b[MicLedAt] = (byte)(lit ? 1 : 0);
        return b;
    }

    /// <summary>The console's "intensity" setting (0 off, 1 strong, 2 medium, 3 weak, as Remote Play numbers it) as a reduction step.</summary>
    public static int Reduction(int consoleIntensity) => consoleIntensity switch { 2 => 3, 3 => 6, _ => 0 };
}

/// <summary>
/// Drives a stream's DualSense outputs through a backend: adaptive triggers (the console's on a PlayStation stream, or
/// impulse rumble made into a trigger vibration on Xbox / PC), the lightbar, player lights and the mute light. Remembers
/// what it set, so the stream menu can take the triggers off and put them back, and the end of the stream leaves the
/// controller as Vexel's launcher has it. Thread-safe; skips sending what's already there.
/// </summary>
public sealed class DualSenseFx(IGamepadBackend backend, Func<DualSenseSettings> settings)
{
    public static readonly (byte R, byte G, byte B) VexelGreen = (0x3D, 0xDC, 0x97);

    private readonly object _lock = new();
    private TriggerEffect _consoleL = TriggerEffect.Off, _consoleR = TriggerEffect.Off;
    private (byte, byte, byte)? _gameLed;
    private int _playerIndex = -1;
    private int _triggerReduction, _rumbleReduction;
    private bool _consoleTriggersOff, _paused, _ended;
    private int _pad;
    private readonly byte[]?[] _sentTriggers = new byte[4][];
    private readonly (TriggerEffect L, TriggerEffect R)[] _impulse = new (TriggerEffect, TriggerEffect)[4];
    private readonly bool?[] _sentMic = new bool?[4];
    private readonly int[] _sentPlayer = { -1, -1, -1, -1 };
    private readonly (byte, byte, byte)?[] _sentLed = new (byte, byte, byte)?[4];

    /// <summary>The pad a PlayStation stream's controller is (its effects go there). Moving it resets the old one.</summary>
    public int Pad
    {
        get { lock (_lock) return _pad; }
        set
        {
            lock (_lock)
            {
                if (value == _pad || value is < 0 or > 3) return;
                int old = _pad;
                _pad = value;
                SendTriggers(old, TriggerEffect.Off, TriggerEffect.Off);
                ApplyConsole();
            }
        }
    }

    public bool IsDualSense(int pad) => backend.Extras(pad).DualSense;

    // ---- PlayStation stream: what the console asks for ---------------------------------------------------------

    /// <summary>The game's trigger effects (a "trigger_effects" message).</summary>
    public void ConsoleTriggers(in TriggerEffect left, in TriggerEffect right)
    {
        lock (_lock) { _consoleL = left; _consoleR = right; ApplyConsole(); }
    }

    public void ConsoleLed(byte r, byte g, byte b)
    {
        lock (_lock) { _gameLed = (r, g, b); ApplyConsole(); }
    }

    public void ConsolePlayerIndex(int index)
    {
        lock (_lock) { _playerIndex = index; ApplyConsole(); }
    }

    /// <summary>The console's own DualSense intensity settings (0 off, 1 strong, 2 medium, 3 weak).</summary>
    public void ConsoleIntensity(int? haptics, int? triggers)
    {
        lock (_lock)
        {
            if (haptics is { } h) _rumbleReduction = DualSenseReport.Reduction(h);
            if (triggers is { } t) { _consoleTriggersOff = t == 0; _triggerReduction = DualSenseReport.Reduction(t); }
            ApplyConsole();
        }
    }

    /// <summary>Apply the settings now (they changed): lights and triggers on a PlayStation stream.</summary>
    public void Refresh() { lock (_lock) ApplyConsole(); }

    private bool _console;

    /// <summary>Start a PlayStation stream's effects: the lightbar (game colour once it says) and triggers as the console sets them.</summary>
    public void BeginConsole() { lock (_lock) { _console = true; _ended = false; ApplyConsole(); } }

    private void ApplyConsole()
    {
        if (!_console || _ended) return;
        var s = settings();
        int pad = _pad;
        bool on = s.AdaptiveTriggers && !_paused && !_consoleTriggersOff;
        SendTriggers(pad, on ? _consoleL : TriggerEffect.Off, on ? _consoleR : TriggerEffect.Off);
        var led = s.Lightbar switch
        {
            DualSenseLightbar.Off => ((byte)0, (byte)0, (byte)0),
            DualSenseLightbar.GameColour when _gameLed is { } g => g,
            _ => VexelGreen,
        };
        SendLed(pad, led);
        // The console numbers players from 0; the lights show 1 to 5. Before it says, player 1.
        SendPlayer(pad, _playerIndex >= 0 ? _playerIndex + 1 : 1);
    }

    // ---- Xbox, cloud and PC streams ----------------------------------------------------------------------------

    /// <summary>
    /// An Xbox game's impulse-trigger rumble (0..1) for a pad. Returns true when it went to a DualSense's triggers (the
    /// caller then leaves it out of the rumble motors); false for other pads or when the setting is off.
    /// </summary>
    public bool ImpulseTriggers(int pad, float left, float right, int durationMs = 0)
    {
        if (pad is < 0 or > 3 || !IsDualSense(pad)) return false;
        var s = settings();
        if (!s.TriggerRumble && !s.TriggerResistance) return false;
        int gen;
        lock (_lock)
        {
            if (_ended) return true;
            var want = (DualSenseTriggers.FromImpulse(s.TriggerRumble ? left : 0, s.TriggerResistance),
                        DualSenseTriggers.FromImpulse(s.TriggerRumble ? right : 0, s.TriggerResistance));
            _impulse[pad] = want;
            gen = ++_impulseGen[pad];
            if (!_paused) SendTriggers(pad, want.Item1, want.Item2);
        }
        // A trigger effect stays until it's changed, but a rumble has a length: stop it when that's up (unless a newer one came).
        if (durationMs > 0 && (left > 0.02f || right > 0.02f))
            _ = Task.Delay(durationMs).ContinueWith(_ =>
            {
                lock (_lock) { if (_impulseGen[pad] != gen) return; }
                ImpulseTriggers(pad, 0, 0);
            });
        return true;
    }
    private readonly int[] _impulseGen = new int[4];

    /// <summary>Xbox / PC: this pad's player lights show its number (slot + 1) and the lightbar is Vexel green (or off).</summary>
    public void PlayerNumber(int pad)
    {
        if (pad is < 0 or > 3) return;
        lock (_lock)
        {
            if (_ended) return;
            var s = settings();
            SendLed(pad, s.Lightbar == DualSenseLightbar.Off ? ((byte)0, (byte)0, (byte)0) : VexelGreen);
            SendPlayer(pad, pad + 1);
            if (s.TriggerResistance && !_paused && !_console) SendTriggers(pad, DualSenseTriggers.Resistance, DualSenseTriggers.Resistance);
        }
    }

    // ---- Both ---------------------------------------------------------------------------------------------------

    /// <summary>The mute light: lit while the microphone is muted; off when it's live or there's no microphone (null).</summary>
    public void MicLed(bool? muted)
    {
        lock (_lock)
        {
            if (_ended) return;
            for (int pad = 0; pad < 4; pad++)
            {
                bool lit = muted == true;
                if (_sentMic[pad] == lit || !IsDualSense(pad)) continue;
                if (backend.SendDualSenseEffect(pad, DualSenseReport.MicLed(lit))) _sentMic[pad] = lit;
            }
        }
    }

    /// <summary>The stream menu is open (true): the triggers go slack so it's comfortable to use; closed: they come back.</summary>
    public void Pause(bool paused)
    {
        lock (_lock)
        {
            if (_paused == paused || _ended) return;
            _paused = paused;
            if (_console) { ApplyConsole(); return; }
            for (int pad = 0; pad < 4; pad++)
            {
                if (!IsDualSense(pad) || _sentTriggers[pad] is null) continue;
                var (l, r) = _impulse[pad];
                if (paused) SendTriggers(pad, TriggerEffect.Off, TriggerEffect.Off);
                else SendTriggers(pad, l, r);
            }
        }
    }

    /// <summary>The stream is over: triggers off, mute light off, lightbar Vexel green and player 1, as the launcher shows it.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            for (int pad = 0; pad < 4; pad++)
            {
                bool touched = _sentTriggers[pad] is not null || _sentMic[pad] is not null || _sentPlayer[pad] >= 0 || _sentLed[pad] is not null;
                if (!touched) continue;
                if (_sentTriggers[pad] is not null) backend.SendDualSenseEffect(pad, DualSenseReport.Triggers(TriggerEffect.Off, TriggerEffect.Off));
                if (_sentMic[pad] == true) backend.SendDualSenseEffect(pad, DualSenseReport.MicLed(false));
                if (_sentLed[pad] is not null) backend.SetLightbar(pad, VexelGreen.R, VexelGreen.G, VexelGreen.B);
                if (_sentPlayer[pad] >= 0) backend.SendDualSenseEffect(pad, DualSenseReport.PlayerLeds(1));
                _sentTriggers[pad] = null; _sentMic[pad] = null; _sentPlayer[pad] = -1; _sentLed[pad] = null;
                _impulse[pad] = default;
            }
            _ended = true;
        }
    }

    private void SendTriggers(int pad, in TriggerEffect l, in TriggerEffect r)
    {
        if (pad is < 0 or > 3 || !IsDualSense(pad)) return;
        var report = DualSenseReport.Triggers(l, r, _triggerReduction, _rumbleReduction);
        // Nothing set yet and nothing wanted: leave the triggers alone.
        if (_sentTriggers[pad] is null && l.IsOff && r.IsOff) return;
        if (_sentTriggers[pad] is { } last && last.AsSpan().SequenceEqual(report)) return;
        if (backend.SendDualSenseEffect(pad, report)) _sentTriggers[pad] = report;
    }

    private void SendLed(int pad, (byte R, byte G, byte B) c)
    {
        if (pad is < 0 or > 3 || _sentLed[pad] == c) return;
        if (backend.SetLightbar(pad, c.R, c.G, c.B)) _sentLed[pad] = c;
    }

    private void SendPlayer(int pad, int player)
    {
        if (pad is < 0 or > 3 || _sentPlayer[pad] == player || !IsDualSense(pad)) return;
        if (backend.SendDualSenseEffect(pad, DualSenseReport.PlayerLeds(player))) _sentPlayer[pad] = player;
    }
}
