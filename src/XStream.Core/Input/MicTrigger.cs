using System.Runtime.InteropServices;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>
/// The microphone button: one or more controller buttons held together (triggers and back paddles too), a key, or both.
/// Kept in settings as text: "Paddle1", "LB+DPadDown", "LT+RT", "Key:F13".
/// </summary>
public readonly record struct MicTrigger(GamepadButtons Buttons, byte Paddles, bool LT, bool RT, int Key = -1)
{
    public static readonly MicTrigger None = new(0, 0, false, false, -1);
    public bool IsEmpty => Buttons == 0 && Paddles == 0 && !LT && !RT && Key < 0;
    private int Count => System.Numerics.BitOperations.PopCount((uint)Buttons) + System.Numerics.BitOperations.PopCount(Paddles) + (LT ? 1 : 0) + (RT ? 1 : 0) + (Key >= 0 ? 1 : 0);
    /// <summary>A single button is kept from the game in a stream; a combo's buttons still reach it.</summary>
    public bool IsSingle => Count == 1;

    public bool Held(in GamepadState s, byte paddles, Func<int, bool>? keyDown = null) =>
        !IsEmpty && (s.Buttons & Buttons) == Buttons && (paddles & Paddles) == Paddles && (!LT || s.LeftTrigger > 0.5f) && (!RT || s.RightTrigger > 0.5f)
        && (Key < 0 || GlobalKeys.Down(Key) || keyDown?.Invoke(Key) == true);

    public static MicTrigger Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return None;
        bool lt = false, rt = false;
        var rest = new List<string>();
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Equals("LT", StringComparison.OrdinalIgnoreCase)) lt = true;
            else if (part.Equals("RT", StringComparison.OrdinalIgnoreCase)) rt = true;
            else rest.Add(part);
        if (rest.Count == 0) return new MicTrigger(0, 0, lt, rt);
        return MacroTrigger.TryParse(string.Join('+', rest), out var t) ? new MicTrigger(t.Buttons, t.Paddles, lt, rt, t.Key) : None;
    }

    private string Join(string macro, string plus) => string.Join(plus, new[] { macro, LT ? "LT" : "", RT ? "RT" : "" }.Where(s => s.Length > 0));
    public string ToText() => Join(new MacroTrigger(Buttons, Paddles, Key).ToText(), "+");

    /// <summary>"LB + Down", "M1", "F13 key". Paddles by this handheld's own names, where it has them.</summary>
    public string Describe(IReadOnlyList<string>? paddleNames = null)
    {
        var parts = new List<string>();
        var b = new MacroTrigger(Buttons, 0, -1).Describe();
        if (b.Length > 0) parts.Add(b);
        if (LT) parts.Add("LT");
        if (RT) parts.Add("RT");
        for (int i = 0; i < 4; i++) if ((Paddles & (1 << i)) != 0) parts.Add(paddleNames is not null && i < paddleNames.Count ? paddleNames[i] : "back paddle " + (i + 1));
        if (Key >= 0) parts.Add(KeyNames.Long(Key) + " key");
        return string.Join(" + ", parts);
    }

    /// <summary>Why it can't be the microphone button (null: it can). Vexel's own buttons, and keys people type with.</summary>
    public string? Refused()
    {
        if (Paddles == 0 && !LT && !RT && Key < 0)
        {
            if (Buttons == GamepadButtons.Nexus) return "The Xbox button opens Vexel's menu.";
            if (Buttons == (GamepadButtons.View | GamepadButtons.Menu)) return "View + Menu opens the menu in streams.";
            if (Buttons == (GamepadButtons.LeftThumb | GamepadButtons.RightThumb)) return "Both sticks pressed in opens Vexel's menu.";
        }
        if (Key >= 0 && !KeyAllowed(Key)) return Key == 66 ? "F9 already works in Vexel and its streams." : "That key has another job. Choose one like F13, or one you don't type with.";
        return null;
    }

    /// <summary>F1, F2, F4-F7, F13-F24, Insert to Page Down, the number pad, Ctrl, Shift, Alt and the extra mouse buttons (the other function keys have jobs in streams).</summary>
    private static bool KeyAllowed(int k) => k is 58 or 59 or (>= 61 and <= 64) or (>= 104 and <= 115) or (>= 73 and <= 78) or (>= 84 and <= 99)
        or 224 or 225 or 226 or 228 or 229 or 230 or (KeyNames.MouseBase + 4) or (KeyNames.MouseBase + 5);
}

/// <summary>Works out a microphone button from what's pressed: everything held down together until it's all let go.</summary>
public sealed class MicCapture
{
    private GamepadButtons _b;
    private byte _p;
    private bool _lt, _rt, _settled;
    private int _key = -1;

    /// <summary>One look at the controller. The result once something was pressed and everything's let go; null until then.</summary>
    public MicTrigger? Sample(in GamepadState s, byte paddles)
    {
        bool lt = s.LeftTrigger > 0.5f, rt = s.RightTrigger > 0.5f, any = s.Buttons != 0 || paddles != 0 || lt || rt;
        if (!_settled) { _settled = !any; return null; } // the press that started this
        if (any) { _b |= s.Buttons; _p |= paddles; _lt |= lt; _rt |= rt; return null; }
        var t = new MicTrigger(_b, _p, _lt, _rt, _key);
        return t.IsEmpty || _keyDown ? null : t;
    }

    private bool _keyDown;
    public void KeyDown(int code) { _key = code; _keyDown = true; _settled = true; }
    public void KeyUp() => _keyDown = false;
    public MicTrigger? KeyOnly => _key >= 0 && !_keyDown && _b == 0 && _p == 0 && !_lt && !_rt ? new MicTrigger(0, 0, false, false, _key) : null;
}

/// <summary>
/// Is a key down, whichever app is in front? Windows and Mac answer directly (nothing is hooked or recorded); on Linux only
/// Vexel's own windows know, through <see cref="Focused"/>.
/// </summary>
public static class GlobalKeys
{
    private static readonly HashSet<int> Seen = [];
    /// <summary>A key of Vexel's window went down or up (used where the system can't be asked).</summary>
    public static void Focused(int code, bool down) { lock (Seen) { if (down) Seen.Add(code); else Seen.Remove(code); } }
    public static void LostFocus() { lock (Seen) Seen.Clear(); }

    public static bool Down(int code)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Vk(code) is var vk and > 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;
            if (OperatingSystem.IsMacOS() && Mac(code) is var mk and >= 0 && CGEventSourceKeyState(1, (ushort)mk)) return true;
        }
        catch { }
        lock (Seen) return Seen.Contains(code);
    }

    /// <summary>SDL scancode to Windows virtual key, for the keys a microphone button can be (0: none). Public for tests.</summary>
    public static int Vk(int c) => c switch
    {
        >= 58 and <= 69 => 0x70 + c - 58,      // F1-F12
        >= 104 and <= 115 => 0x7C + c - 104,   // F13-F24
        73 => 0x2D, 74 => 0x24, 75 => 0x21, 76 => 0x2E, 77 => 0x23, 78 => 0x22,
        84 => 0x6F, 85 => 0x6A, 86 => 0x6D, 87 => 0x6B, 88 => 0x0D, >= 89 and <= 97 => 0x61 + c - 89, 98 => 0x60, 99 => 0x6E,
        224 => 0xA2, 225 => 0xA0, 226 => 0xA4, 228 => 0xA3, 229 => 0xA1, 230 => 0xA5,
        KeyNames.MouseBase + 4 => 0x05, KeyNames.MouseBase + 5 => 0x06,
        _ => 0,
    };

    private static int Mac(int c) => c switch
    {
        58 => 0x7A, 59 => 0x78, 60 => 0x63, 61 => 0x76, 62 => 0x60, 63 => 0x61, 64 => 0x62, 65 => 0x64, 67 => 0x6D, 69 => 0x6F,
        104 => 0x69, 105 => 0x6B, 106 => 0x71, 107 => 0x6A, 108 => 0x40, 109 => 0x4F, 110 => 0x50, 111 => 0x5A,
        74 => 0x73, 75 => 0x74, 76 => 0x75, 77 => 0x77, 78 => 0x79,
        224 => 0x3B, 225 => 0x38, 226 => 0x3A, 228 => 0x3E, 229 => 0x3C, 230 => 0x3D,
        _ => -1,
    };

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    [return: MarshalAs(UnmanagedType.I1)] private static extern bool CGEventSourceKeyState(int state, ushort key);
}
