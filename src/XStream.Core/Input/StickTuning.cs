using System.Globalization;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>How a stick's movement turns into what the console gets, between the deadzones.</summary>
public enum StickCurve : byte
{
    /// <summary>Straight: half way is half speed.</summary>
    Linear,
    /// <summary>Slow near the centre for fine aim, fast at the edge (power 2).</summary>
    Smooth,
    /// <summary>Quick off the centre (power 0.5).</summary>
    Aggressive,
    /// <summary>Your own power (<see cref="StickShape.Exponent"/>): above 1 is gentler near the centre, below 1 quicker.</summary>
    Custom,
}

/// <summary>
/// One stick's feel. Radial: the deadzones and the curve act on how far the stick is pushed, never on its direction,
/// so diagonals stay diagonal. Between <see cref="Inner"/> and <see cref="Outer"/> the movement is rescaled to the
/// whole range (no jump at the edge of the deadzone), shaped by the curve, then lifted by <see cref="AntiDeadzone"/>
/// so the smallest push already gets past the game's own deadzone.
/// </summary>
public readonly record struct StickShape(float Inner, float Outer, StickCurve Curve, float Exponent, float AntiDeadzone)
{
    /// <summary>What every stick did before tuning existed: a small radial deadzone (games apply their own).</summary>
    public const float DefaultInner = 0.04f;
    public static readonly StickShape Default = new(DefaultInner, 1, StickCurve.Linear, 1, 0);

    public const float MaxInner = 0.5f, MinOuter = 0.6f, MaxAnti = 0.5f, MinExponent = 0.3f, MaxExponent = 3f;

    /// <summary>The power the curve raises the rescaled movement to.</summary>
    public float Power => Curve switch
    {
        StickCurve.Smooth => 2f,
        StickCurve.Aggressive => 0.5f,
        StickCurve.Custom => Math.Clamp(Exponent, MinExponent, MaxExponent),
        _ => 1f,
    };

    /// <summary>Within the allowed ranges (outer always clear of inner).</summary>
    public StickShape Clamped()
    {
        float inner = Math.Clamp(Inner, 0, MaxInner);
        float outer = Math.Clamp(Outer, Math.Max(MinOuter, inner + 0.1f), 1);
        return new StickShape(inner, outer, Curve, Math.Clamp(Exponent, MinExponent, MaxExponent), Math.Clamp(AntiDeadzone, 0, MaxAnti));
    }

    /// <summary>How far the console's stick goes (0..1) for a push of <paramref name="m"/> (0..1).</summary>
    public float Response(float m)
    {
        if (m <= Inner || m <= 0) return 0;
        float t = Math.Min(1, (m - Inner) / Math.Max(1e-4f, Outer - Inner));
        float p = Power;
        if (p != 1) t = MathF.Pow(t, p);
        return AntiDeadzone > 0 ? AntiDeadzone + (1 - AntiDeadzone) * t : t;
    }

    /// <summary>Apply to a stick position (radial: same direction, new distance). Allocation-free.</summary>
    public (float x, float y) Apply(float x, float y)
    {
        float mag = MathF.Sqrt(x * x + y * y);
        if (mag <= Inner || mag == 0) return (0, 0);
        float r = Response(Math.Min(1, mag));
        return (x / mag * r, y / mag * r);
    }
}

/// <summary>One trigger's feel: a deadzone (rescaled, like the sticks), and hair trigger (any pull is a full pull).</summary>
public readonly record struct TriggerShape(float Deadzone, bool Hair)
{
    public static readonly TriggerShape Default = new(0, false);
    public const float MaxDeadzone = 0.5f;
    /// <summary>With hair trigger and no deadzone, a pull must still be this much (resting triggers report a little noise).</summary>
    public const float HairMin = 0.02f;

    public float Apply(float v)
    {
        float dz = Hair ? Math.Max(Deadzone, HairMin) : Deadzone;
        if (v <= dz) return 0;
        return Hair ? 1 : Math.Min(1, (v - dz) / (1 - dz));
    }
}

/// <summary>
/// Stick deadzones and response curves, and trigger deadzones and hair trigger, for one layout. Stored as text in the
/// same style as the turbo buttons, listing only what differs from the default:
/// "LS:inner=0.08,outer=0.95,curve=smooth,anti=0.1;RS:curve=1.6;RT:dz=0.05,hair" (a number for the curve is a custom
/// power). Applied by the input pump first, before gyro, remapping and turbo.
/// </summary>
public sealed record StickTuning(StickShape Left, StickShape Right, TriggerShape LeftTrigger, TriggerShape RightTrigger)
{
    public static readonly StickTuning Default = new(StickShape.Default, StickShape.Default, TriggerShape.Default, TriggerShape.Default);

    public bool IsDefault => this == Default;

    /// <summary>A plain radial deadzone on both sticks and a plain trigger deadzone (the pump's options before tuning).</summary>
    public static StickTuning Plain(float stickDeadzone, float triggerDeadzone) => new(
        StickShape.Default with { Inner = stickDeadzone }, StickShape.Default with { Inner = stickDeadzone },
        new TriggerShape(triggerDeadzone, false), new TriggerShape(triggerDeadzone, false));

    /// <summary>Apply to a pad's sticks and triggers (buttons untouched). Allocation-free.</summary>
    public GamepadState Apply(in GamepadState s)
    {
        var (lx, ly) = Left.Apply(s.LeftX, s.LeftY);
        var (rx, ry) = Right.Apply(s.RightX, s.RightY);
        return s with { LeftX = lx, LeftY = ly, RightX = rx, RightY = ry, LeftTrigger = LeftTrigger.Apply(s.LeftTrigger), RightTrigger = RightTrigger.Apply(s.RightTrigger) };
    }

    public static StickTuning Parse(string? text) => Parse(text, out _);

    /// <summary>Parse the text; unknown parts are skipped (listed in <paramref name="problems"/>), values kept in range.</summary>
    public static StickTuning Parse(string? text, out List<string> problems)
    {
        problems = [];
        if (string.IsNullOrWhiteSpace(text)) return Default;
        StickShape l = StickShape.Default, r = StickShape.Default;
        TriggerShape lt = TriggerShape.Default, rt = TriggerShape.Default;
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split(':', 2, StringSplitOptions.TrimEntries);
            string which = kv[0].ToLowerInvariant();
            string body = kv.Length > 1 ? kv[1] : "";
            switch (which)
            {
                case "ls" or "left": l = ParseStick(body, problems); break;
                case "rs" or "right": r = ParseStick(body, problems); break;
                case "lt": lt = ParseTrigger(body, problems); break;
                case "rt": rt = ParseTrigger(body, problems); break;
                default: problems.Add(part); break;
            }
        }
        var t = new StickTuning(l.Clamped(), r.Clamped(), lt, rt);
        return t == Default ? Default : t;
    }

    private static StickShape ParseStick(string body, List<string> problems)
    {
        var s = StickShape.Default;
        foreach (var item in body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = item.Split('=', 2, StringSplitOptions.TrimEntries);
            string key = kv[0].ToLowerInvariant(), val = kv.Length > 1 ? kv[1] : "";
            bool num = float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float f);
            switch (key)
            {
                case "inner" when num: s = s with { Inner = f }; break;
                case "outer" when num: s = s with { Outer = f }; break;
                case "anti" when num: s = s with { AntiDeadzone = f }; break;
                case "curve" when num: s = s with { Curve = StickCurve.Custom, Exponent = f }; break;
                case "curve" when Enum.TryParse<StickCurve>(val, true, out var c) && c != StickCurve.Custom: s = s with { Curve = c }; break;
                default: problems.Add(item); break;
            }
        }
        return s;
    }

    private static TriggerShape ParseTrigger(string body, List<string> problems)
    {
        var t = TriggerShape.Default;
        foreach (var item in body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = item.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv[0].Equals("hair", StringComparison.OrdinalIgnoreCase)) t = t with { Hair = true };
            else if (kv[0].Equals("dz", StringComparison.OrdinalIgnoreCase) && kv.Length > 1
                     && float.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                t = t with { Deadzone = Math.Clamp(f, 0, TriggerShape.MaxDeadzone) };
            else problems.Add(item);
        }
        return t;
    }

    /// <summary>Back to text: only what differs from the default, in a fixed order (LS, RS, LT, RT).</summary>
    public string ToText()
    {
        var parts = new List<string>();
        if (StickText(Left) is { Length: > 0 } a) parts.Add("LS:" + a);
        if (StickText(Right) is { Length: > 0 } b) parts.Add("RS:" + b);
        if (TriggerText(LeftTrigger) is { Length: > 0 } c) parts.Add("LT:" + c);
        if (TriggerText(RightTrigger) is { Length: > 0 } d) parts.Add("RT:" + d);
        return string.Join(";", parts);
    }

    private static string N(float v) => Math.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static string StickText(StickShape s)
    {
        var d = StickShape.Default;
        var items = new List<string>();
        if (s.Inner != d.Inner) items.Add("inner=" + N(s.Inner));
        if (s.Outer != d.Outer) items.Add("outer=" + N(s.Outer));
        if (s.Curve == StickCurve.Custom) items.Add("curve=" + N(s.Exponent));
        else if (s.Curve != StickCurve.Linear) items.Add("curve=" + s.Curve.ToString().ToLowerInvariant());
        if (s.AntiDeadzone != 0) items.Add("anti=" + N(s.AntiDeadzone));
        return string.Join(",", items);
    }

    private static string TriggerText(TriggerShape t)
    {
        var items = new List<string>();
        if (t.Deadzone != 0) items.Add("dz=" + N(t.Deadzone));
        if (t.Hair) items.Add("hair");
        return string.Join(",", items);
    }

    /// <summary>A few words for logs and the profile summary ("left stick: smooth, deadzone 8%; hair triggers").</summary>
    public string Describe()
    {
        if (IsDefault) return "";
        var parts = new List<string>();
        void Stick(string name, StickShape s)
        {
            if (s == StickShape.Default) return;
            var bits = new List<string>();
            if (s.Curve != StickCurve.Linear) bits.Add(s.Curve == StickCurve.Custom ? $"curve {s.Exponent:0.##}" : s.Curve.ToString().ToLowerInvariant());
            if (s.Inner != StickShape.DefaultInner) bits.Add($"deadzone {s.Inner * 100:0}%");
            if (s.Outer != 1) bits.Add($"outer {s.Outer * 100:0}%");
            if (s.AntiDeadzone > 0) bits.Add($"anti-deadzone {s.AntiDeadzone * 100:0}%");
            parts.Add(name + ": " + string.Join(", ", bits));
        }
        Stick("left stick", Left);
        Stick("right stick", Right);
        if (LeftTrigger.Hair && RightTrigger.Hair) parts.Add("hair triggers");
        else if (LeftTrigger.Hair) parts.Add("hair LT");
        else if (RightTrigger.Hair) parts.Add("hair RT");
        if (LeftTrigger.Deadzone > 0 || RightTrigger.Deadzone > 0) parts.Add($"trigger deadzone {Math.Max(LeftTrigger.Deadzone, RightTrigger.Deadzone) * 100:0}%");
        return string.Join("; ", parts);
    }
}
