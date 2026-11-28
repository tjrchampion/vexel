using System.Globalization;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>
/// What starts a macro: one or more buttons held together (Xbox buttons and Paddle1-4), and/or a key on the keyboard.
/// One button (or paddle) on its own is taken over by the macro: it no longer reaches the game. A combo ("LB+A") still
/// works as those buttons, except while its macro plays.
/// </summary>
public readonly record struct MacroTrigger(GamepadButtons Buttons, byte Paddles, int Key = -1)
{
    public bool IsEmpty => Buttons == GamepadButtons.None && Paddles == 0 && Key < 0;
    /// <summary>A single button, paddle or key (vs a combo).</summary>
    public bool IsSingle => System.Numerics.BitOperations.PopCount((uint)Buttons) + System.Numerics.BitOperations.PopCount(Paddles) + (Key >= 0 ? 1 : 0) == 1;

    public bool Held(GamepadButtons b, byte paddles, Func<int, bool>? keyDown) =>
        !IsEmpty && (b & Buttons) == Buttons && (paddles & Paddles) == Paddles && (Key < 0 || keyDown?.Invoke(Key) == true);

    public static bool TryParse(string text, out MacroTrigger t)
    {
        t = default;
        GamepadButtons b = 0; byte p = 0; int key = -1;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("Key:", StringComparison.OrdinalIgnoreCase))
            {
                if (!KeyNames.TryParse(part[4..], out key)) return false;
            }
            else if (part.StartsWith("Paddle", StringComparison.OrdinalIgnoreCase) && int.TryParse(part[6..], out int n) && n is >= 1 and <= 4)
                p |= (byte)(1 << (n - 1));
            else if (ControllerMapping.IsButton(part, out var one)) b |= one;
            else return false;
        }
        t = new MacroTrigger(b, p, key);
        return !t.IsEmpty;
    }

    public string ToText()
    {
        var parts = new List<string>();
        foreach (var bb in Enum.GetValues<GamepadButtons>()) if (bb != 0 && (Buttons & bb) != 0) parts.Add(bb.ToString());
        for (int i = 0; i < 4; i++) if ((Paddles & (1 << i)) != 0) parts.Add("Paddle" + (i + 1));
        if (Key >= 0) parts.Add("Key:" + KeyNames.Name(Key));
        return string.Join("+", parts);
    }

    /// <summary>For the launcher ("LB + A", "P1", "G key").</summary>
    public string Describe()
    {
        var parts = new List<string>();
        foreach (var bb in Enum.GetValues<GamepadButtons>()) if (bb != 0 && (Buttons & bb) != 0) parts.Add(MacroStep.Short(bb.ToString()));
        for (int i = 0; i < 4; i++) if ((Paddles & (1 << i)) != 0) parts.Add("P" + (i + 1));
        if (Key >= 0) parts.Add(KeyNames.Long(Key) + " key");
        return string.Join(" + ", parts);
    }
}

/// <summary>One step of a macro: these buttons held for this long (no buttons: a wait). Bits as <see cref="ButtonModes"/> (Xbox buttons, then LT, RT).</summary>
public readonly record struct MacroStep(uint Bits, int Ms)
{
    public const int MinMs = 10, DefaultPressMs = 80;
    public bool IsWait => Bits == 0;

    public static MacroStep Wait(int ms) => new(0, ms);
    public static MacroStep Press(string names, int ms = DefaultPressMs) => TryBits(names, out uint b) ? new(b, ms) : throw new ArgumentException(names);

    /// <summary>"A+B" (and LT / RT) to bits.</summary>
    public static bool TryBits(string names, out uint bits)
    {
        bits = 0;
        foreach (var n in names.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (n.ToLowerInvariant())
            {
                case "lt" or "lefttrigger": bits |= ButtonModes.LeftTriggerBit; continue;
                case "rt" or "righttrigger": bits |= ButtonModes.RightTriggerBit; continue;
            }
            if (!ControllerMapping.IsButton(n, out var b)) return false;
            bits |= (uint)b;
        }
        return bits != 0;
    }

    public static string Names(uint bits, Func<string, string>? name = null)
    {
        name ??= s => s;
        var parts = new List<string>();
        foreach (var b in Enum.GetValues<GamepadButtons>()) if (b != 0 && (bits & (uint)b) != 0) parts.Add(name(b.ToString()));
        if ((bits & ButtonModes.LeftTriggerBit) != 0) parts.Add(name("LT"));
        if ((bits & ButtonModes.RightTriggerBit) != 0) parts.Add(name("RT"));
        return string.Join("+", parts);
    }

    public string ToText() => IsWait ? $"wait:{Ms}" : Ms == DefaultPressMs ? Names(Bits) : $"{Names(Bits)}:{Ms}";

    /// <summary>For the launcher ("A", "LB + A for 200 ms", "wait 50 ms").</summary>
    public string Describe() => IsWait ? $"wait {Ms} ms" : Names(Bits, Short).Replace("+", " + ") + (Ms == DefaultPressMs ? "" : $" for {Ms} ms");

    public static string Short(string name) => name switch
    {
        "LeftShoulder" => "LB", "RightShoulder" => "RB", "LeftThumb" => "LS", "RightThumb" => "RS",
        "DPadUp" => "Up", "DPadDown" => "Down", "DPadLeft" => "Left", "DPadRight" => "Right", "Nexus" => "Xbox",
        _ => name,
    };
}

/// <summary>A trigger and the steps it plays.</summary>
public sealed record Macro(MacroTrigger Trigger, MacroStep[] Steps)
{
    /// <summary>Longest a macro may run, so a wrong one can't hold the controller for long.</summary>
    public const int MaxTotalMs = 10_000;
    public const int MaxSteps = 64;
    public int TotalMs { get; } = Steps.Sum(s => s.Ms);

    public string ToText() => Trigger.ToText() + "=" + string.Join(",", Steps.Select(s => s.ToText()));
    public string Describe() => string.Join(", ", Steps.Select(s => s.Describe()));

    /// <summary>
    /// Kept safe and playable: steps limited to <see cref="MaxSteps"/> and the whole to <see cref="MaxTotalMs"/> (the
    /// last step shortened), and a short release put between two
    /// identical presses in a row so both count.
    /// </summary>
    public static Macro Make(MacroTrigger trigger, IEnumerable<MacroStep> steps)
    {
        var list = new List<MacroStep>();
        int total = 0;
        foreach (var raw in steps)
        {
            var s = raw with { Ms = Math.Clamp(raw.Ms, MacroStep.MinMs, MaxTotalMs) };
            if (list.Count > 0 && !s.IsWait && list[^1].Bits == s.Bits) Add(MacroStep.Wait(20));
            Add(s);
            if (total >= MaxTotalMs || list.Count >= MaxSteps) break;
        }
        // Waits at the end do nothing.
        while (list.Count > 0 && list[^1].IsWait) list.RemoveAt(list.Count - 1);
        return new Macro(trigger, list.ToArray());

        void Add(MacroStep s)
        {
            if (total >= MaxTotalMs || list.Count >= MaxSteps) return;
            if (total + s.Ms > MaxTotalMs) s = s with { Ms = MaxTotalMs - total };
            if (s.Ms < MacroStep.MinMs) return;
            list.Add(s);
            total += s.Ms;
        }
    }
}

/// <summary>
/// Macros from settings: "Paddle1=A,wait:50,B;LeftShoulder+A=X+Y:120;Key:G=RT:300". Each is a trigger, '=', then
/// steps separated by commas: buttons joined with '+' (pressed together, 80 ms unless ":ms" says otherwise) or
/// "wait:ms". Macros are separated by ';'. The input pump plays them into the controller stream after turbo and toggle.
/// </summary>
public sealed class MacroSet
{
    public const int MaxMacros = 16;
    public static readonly MacroSet None = new([]);

    public IReadOnlyList<Macro> Items { get; }
    public bool IsEmpty => Items.Count == 0;
    private readonly bool _anyKey;
    private readonly GamepadButtons _singleButtons;
    private readonly byte _singlePaddles;

    public MacroSet(IReadOnlyList<Macro> items)
    {
        Items = items.Where(m => m.Steps.Length > 0 && !m.Trigger.IsEmpty).Take(MaxMacros).ToArray();
        foreach (var m in Items)
        {
            _anyKey |= m.Trigger.Key >= 0;
            if (!m.Trigger.IsSingle) continue;
            _singleButtons |= m.Trigger.Buttons;
            _singlePaddles |= m.Trigger.Paddles;
        }
    }

    public static MacroSet Parse(string? text) => Parse(text, out _);

    /// <summary>Parse the text; macros that don't make sense are skipped (listed in <paramref name="problems"/>).</summary>
    public static MacroSet Parse(string? text, out List<string> problems)
    {
        problems = [];
        if (string.IsNullOrWhiteSpace(text)) return None;
        var list = new List<Macro>();
        foreach (var raw in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = raw.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length != 2 || !MacroTrigger.TryParse(kv[0], out var trigger)) { problems.Add(raw); continue; }
            var steps = new List<MacroStep>();
            bool ok = true;
            foreach (var token in kv[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryStep(token, out var s)) steps.Add(s);
                else { ok = false; break; }
            }
            if (!ok || steps.Count == 0) { problems.Add(raw); continue; }
            var m = Macro.Make(trigger, steps);
            if (m.Steps.Length == 0) { problems.Add(raw); continue; }
            list.Add(m);
        }
        return list.Count == 0 ? None : new MacroSet(list);
    }

    private static readonly System.Text.RegularExpressions.Regex StepPattern = new(
        @"^(?<b>[A-Za-z0-9+ ]+?)\s*(?:(?::|\bfor\b)\s*)?(?<ms>\d+)?\s*(?:ms)?$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// One step, as stored ("wait:50", "A+B:120") or as the launcher shows it ("wait 50 ms", "LB + A for 200 ms", "A").
    /// </summary>
    public static bool TryStep(string token, out MacroStep step)
    {
        step = default;
        string t = token.Trim();
        if (t.StartsWith("wait", StringComparison.OrdinalIgnoreCase))
        {
            string num = t[4..].Trim().TrimStart(':').Trim();
            if (num.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) num = num[..^2].Trim();
            if (!int.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w)) return false;
            step = MacroStep.Wait(w);
            return true;
        }
        var m = StepPattern.Match(t);
        if (!m.Success || !MacroStep.TryBits(m.Groups["b"].Value, out uint bits)) return false;
        int ms = m.Groups["ms"].Success ? int.Parse(m.Groups["ms"].Value, CultureInfo.InvariantCulture) : MacroStep.DefaultPressMs;
        step = new MacroStep(bits, ms);
        return true;
    }

    /// <summary>Steps written as the launcher shows them ("A, wait 50 ms, B"), or null when one can't be read (<paramref name="bad"/> says which).</summary>
    public static List<MacroStep>? TrySteps(string text, out string bad)
    {
        bad = "";
        var list = new List<MacroStep>();
        foreach (var token in text.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryStep(token, out var s)) { bad = token; return null; }
            list.Add(s);
        }
        return list;
    }

    public string ToText() => string.Join(";", Items.Select(m => m.ToText()));

    public MacroSet With(Macro m, int replace = -1)
    {
        var list = Items.ToList();
        if (replace >= 0 && replace < list.Count) list[replace] = m; else list.Add(m);
        return new MacroSet(list);
    }

    public MacroSet Without(int index) => new(Items.Where((_, i) => i != index).ToArray());

    // ---- Per pad, on the input thread ---------------------------------------------------------------------

    /// <summary>One pad's macro playback: which is playing (index + 1; 0 none), since when, time spent paused, triggers held last poll.</summary>
    public struct State
    {
        public int Playing;
        public double StartMs, PausedSinceMs, PausedMs;
        public uint Held;
        public bool Paused;
        public void Clear() => this = default;
    }

    /// <summary>
    /// Before remapping: start (or, pressed again, cancel) a macro on its trigger, and take the trigger out of what goes
    /// on to the game (a single button or paddle always; a combo while its macro plays). While <paramref name="paused"/>
    /// (the stream menu has the controller) nothing starts or stops, the clock stands still, and every button passes
    /// through so the menu works. Allocation-free.
    /// </summary>
    public void Detect(ref GamepadButtons b, ref byte paddles, Func<int, bool>? keyDown, ref State st, double nowMs, bool paused)
    {
        uint held = 0;
        for (int i = 0; i < Items.Count; i++)
            if (Items[i].Trigger.Held(b, paddles, _anyKey ? keyDown : null)) held |= 1u << i;
        uint rising = held & ~st.Held;
        st.Held = held;

        if (paused)
        {
            if (!st.Paused) { st.Paused = true; st.PausedSinceMs = nowMs; }
            return;
        }
        if (st.Paused) { st.Paused = false; st.PausedMs += nowMs - st.PausedSinceMs; }

        // One that has just run out lets go of its trigger now, not a poll later.
        if (st.Playing > 0 && nowMs - st.StartMs - st.PausedMs >= Math.Min(Macro.MaxTotalMs, Items[st.Playing - 1].TotalMs)) st.Playing = 0;
        if (rising != 0)
        {
            int first = System.Numerics.BitOperations.TrailingZeroCount(rising);
            if (st.Playing == first + 1) st.Playing = 0; // pressed again: stop
            else { st.Playing = first + 1; st.StartMs = nowMs; st.PausedMs = 0; }
        }

        b &= ~_singleButtons;
        paddles = (byte)(paddles & ~_singlePaddles);
        if (st.Playing > 0) { var t = Items[st.Playing - 1].Trigger; b &= ~t.Buttons; paddles = (byte)(paddles & ~t.Paddles); }
    }

    /// <summary>After turbo and toggle: add the playing macro's buttons for this moment (and end it when it's done). Allocation-free.</summary>
    public GamepadState Play(in GamepadState s, ref State st, double nowMs)
    {
        if (st.Playing == 0 || st.Paused) return s;
        var m = Items[st.Playing - 1];
        double t = nowMs - st.StartMs - st.PausedMs;
        uint bits = 0;
        bool done = true;
        if (t < Macro.MaxTotalMs)
        {
            double end = 0;
            foreach (var step in m.Steps)
            {
                end += step.Ms;
                if (t < end) { bits = step.Bits; done = false; break; }
            }
        }
        if (done) { st.Playing = 0; return s; }
        if (bits == 0) return s;
        return s with
        {
            Buttons = s.Buttons | (GamepadButtons)(bits & 0xFFFF),
            LeftTrigger = (bits & ButtonModes.LeftTriggerBit) != 0 ? 1f : s.LeftTrigger,
            RightTrigger = (bits & ButtonModes.RightTriggerBit) != 0 ? 1f : s.RightTrigger,
        };
    }
}

/// <summary>
/// Records a macro from a controller: each change in what's held closes a step. Buttons already held when recording
/// starts are ignored until let go (the press that started it), the quiet before the first press and after the last is
/// dropped, and it's full at <see cref="Macro.MaxTotalMs"/>. Times are rounded to 10 ms.
/// </summary>
public sealed class MacroRecorder
{
    private readonly List<MacroStep> _steps = [];
    private uint _ignore, _bits;
    private double _since, _start;
    private bool _started;

    public MacroRecorder(uint heldAtStart, double nowMs) { _ignore = heldAtStart; _start = _since = nowMs; }

    /// <summary>Bits for a pad state (buttons, and each trigger pulled half way or more).</summary>
    public static uint Bits(in GamepadState s) =>
        (uint)s.Buttons | (s.LeftTrigger >= 0.5f ? ButtonModes.LeftTriggerBit : 0) | (s.RightTrigger >= 0.5f ? ButtonModes.RightTriggerBit : 0);

    /// <summary>Something has been pressed.</summary>
    public bool HasSteps => _started;
    /// <summary>Recording time used (from the first press).</summary>
    public double ElapsedMs(double nowMs) => _started ? nowMs - _start : 0;
    public bool IsFull(double nowMs) => _started && nowMs - _start >= Macro.MaxTotalMs;
    /// <summary>Nothing held for this long since the last change (the recording can stop by itself).</summary>
    public double QuietMs(double nowMs) => _started && _bits == 0 ? nowMs - _since : 0;

    public void Sample(uint bits, double nowMs)
    {
        _ignore &= bits;
        bits &= ~_ignore;
        if (bits == _bits) return;
        if (!_started)
        {
            if (bits == 0) return;
            _started = true;
            _start = _since = nowMs;
            _bits = bits;
            return;
        }
        Close(nowMs);
        _bits = bits;
        _since = nowMs;
    }

    private void Close(double nowMs)
    {
        int ms = (int)(Math.Round((nowMs - _since) / 10) * 10);
        _steps.Add(new MacroStep(_bits, Math.Max(MacroStep.MinMs, ms)));
    }

    /// <summary>The recorded steps (empty when nothing was pressed).</summary>
    public IReadOnlyList<MacroStep> Finish(double nowMs)
    {
        if (_started && _bits != 0) { Close(nowMs); _bits = 0; _since = nowMs; }
        return Macro.Make(default, _steps).Steps;
    }
}
