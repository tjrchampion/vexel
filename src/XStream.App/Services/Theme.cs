using Avalonia;
using Avalonia.Media;

namespace XStream.App.Services;

/// <summary>
/// Vexel's colours: an accent (green by default) and a background (dark, black for OLED screens, or slate). Applied
/// live by recolouring the app's own brushes in place (everything that uses them, including Fluent's toggles, sliders
/// and focus rings, changes at once) and replacing the tints, glows and gradients the views take as dynamic resources.
/// Vexel's logo and the controllers' own button colours (Xbox's green A) stay as they are.
/// </summary>
public static class Theme
{
    public sealed record Accent(string Key, string Name, Color Color);
    public sealed record Background(string Key, string Name, Color Bg, Color Sidebar, Color Surface, Color Surface2, Color Surface3, Color Line,
        Color Text, Color Muted, Color Faint, bool Light = false);

    public static readonly IReadOnlyList<Accent> Accents =
    [
        new("green", "Vexel green", Color.Parse("#3DDC97")),
        new("blue", "Blue", Color.Parse("#4C9BFF")),
        new("cyan", "Cyan", Color.Parse("#2FD3E0")),
        new("violet", "Violet", Color.Parse("#9D7BFF")),
        new("pink", "Pink", Color.Parse("#FF6FB1")),
        new("red", "Red", Color.Parse("#FF5A5F")),
        new("orange", "Orange", Color.Parse("#FF9A3D")),
        new("gold", "Gold", Color.Parse("#F5C542")),
        new("white", "White", Color.Parse("#E6E8EB")),
    ];

    public static readonly IReadOnlyList<Background> Backgrounds =
    [
        new("dark", "Dark", C("#0C0E12"), C("#111419"), C("#161A20"), C("#1D222A"), C("#262C36"), C("#262B33"), C("#ECEEF1"), C("#8E98A5"), C("#5D6672")),
        new("black", "Black (OLED)", C("#000000"), C("#060708"), C("#0D0F12"), C("#15181C"), C("#1F2329"), C("#1C1F24"), C("#ECEEF1"), C("#8E98A5"), C("#5D6672")),
        new("slate", "Slate", C("#0E1320"), C("#131A29"), C("#182031"), C("#1F293C"), C("#29344A"), C("#263046"), C("#ECEEF1"), C("#929CB0"), C("#626D82")),
        new("light", "Light", C("#F2F4F7"), C("#E8ECF1"), C("#FFFFFF"), C("#F0F2F5"), C("#E2E6EC"), C("#DCE1E8"), C("#14181D"), C("#596372"), C("#8A94A2"), Light: true),
    ];

    /// <summary>The accent in use (for code that draws with it).</summary>
    public static Color AccentColor { get; private set; } = Accents[0].Color;
    public static Color BgColor { get; private set; } = Backgrounds[0].Bg;
    public static Color MutedColor { get; private set; } = Backgrounds[0].Muted;
    public static Color FaintColor { get; private set; } = Backgrounds[0].Faint;
    public static bool IsLight { get; private set; }
    private static Color C(string hex) => Color.Parse(hex);
    public static event Action? Changed;

    /// <summary>Couch mode's background: "art", or one of <see cref="Controls.AnimatedBackdrop.Kinds"/>.</summary>
    public static string CouchBackground { get; private set; } = "art";
    public static void SetCouchBackground(string? kind)
    {
        CouchBackground = string.IsNullOrEmpty(kind) ? "art" : kind;
        Changed?.Invoke();
    }

    public static Accent AccentFor(string? key) => Accents.FirstOrDefault(a => a.Key == key) ?? Accents[0];
    public static Background BackgroundFor(string? key) => Backgrounds.FirstOrDefault(b => b.Key == key) ?? Backgrounds[0];

    /// <summary>Recolours the app. Call on the UI thread (at start, before the window, and whenever it's changed).</summary>
    public static void Apply(string? accentKey, string? backgroundKey)
    {
        if (Application.Current is not { } app) return;
        var res = app.Resources;
        var bg = BackgroundFor(backgroundKey);
        var a = ForBackground(AccentFor(accentKey), bg);
        AccentColor = a;
        BgColor = bg.Bg;
        MutedColor = bg.Muted;
        FaintColor = bg.Faint;
        IsLight = bg.Light;
        // Light or dark for Fluent's own controls (text boxes, scroll bars, toggles off), then Vexel's colours on top.
        app.RequestedThemeVariant = bg.Light ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;

        var hover = Mix(a, Colors.White, 0.18);
        var pressed = Mix(a, Colors.Black, 0.15);
        var on = OnColor(a);

        // The app's own brushes (used everywhere as StaticResource): recoloured in place.
        Brush(res, "Accent", a);
        Brush(res, "AccentHover", hover);
        Brush(res, "AccentPressed", pressed);
        Brush(res, "AccentSoft", Alpha(a, 0x1F));
        Brush(res, "AccentFaint", Alpha(a, 0x14));
        Brush(res, "AccentLine", Alpha(a, 0x55));
        Brush(res, "AccentLineStrong", Alpha(a, 0x80));
        Brush(res, "OnAccent", on);
        Brush(res, "Bg", bg.Bg);
        Brush(res, "Sidebar", bg.Sidebar);
        Brush(res, "Surface", bg.Surface);
        Brush(res, "Surface2", bg.Surface2);
        Brush(res, "Surface3", bg.Surface3);
        Brush(res, "Line", bg.Line);
        Brush(res, "Text", bg.Text);
        Brush(res, "Muted", bg.Muted);
        Brush(res, "Faint", bg.Faint);

        // Fluent's controls (toggles, sliders, focus rings).
        Brush(res, "SystemControlHighlightAccentBrush", a);
        Brush(res, "FocusStrokeColorOuter", a);
        Brush(res, "ToggleSwitchKnobFillOn", on);
        Brush(res, "ToggleSwitchKnobFillOnPointerOver", on);
        Brush(res, "ToggleSwitchKnobFillOnPressed", on);
        res["SystemAccentColor"] = a;
        res["SystemAccentColorDark1"] = pressed;
        res["SystemAccentColorDark2"] = Mix(a, Colors.Black, 0.3);
        res["SystemAccentColorLight1"] = hover;
        res["SystemAccentColorLight2"] = Mix(a, Colors.White, 0.32);

        // Tints, glows and gradients (DynamicResource in the views).
        res["AccentColor"] = a;
        res["AccentTint"] = Alpha(a, 0x2A);
        res["AccentTintSoft"] = Alpha(a, 0x1A);
        res["AccentGlowColor"] = Alpha(a, 0x59);
        res["AccentClear"] = Alpha(a, 0x00);
        res["AccentGlow"] = BoxShadows.Parse($"0 0 24 4 {Hex(Alpha(a, 0xB3))}");
        res["AccentGlowBig"] = BoxShadows.Parse($"0 0 40 4 {Hex(Alpha(a, 0x80))}");
        res["AccentGlowNone"] = BoxShadows.Parse($"0 0 0 0 {Hex(Alpha(a, 0x00))}");
        // The background at every opacity the views fade it at (image fades, chips, scrims).
        // The text colour at the opacities the views use for quiet icons, labels and borders.
        foreach (var x in new byte[] { 0x33, 0x40, 0x55, 0x59, 0x73, 0x80, 0x99, 0xB3, 0xCC, 0xD9, 0xE6, 0xF2 })
            res[$"FgA{x:X2}Brush"] = new SolidColorBrush(Alpha(bg.Text, x));
        foreach (var x in new byte[] { 0x00, 0x40, 0x66, 0x80, 0x99, 0xB3, 0xCC, 0xD9, 0xE6, 0xEE, 0xF0, 0xF2, 0xF7, 0xFF })
        {
            res[$"BgA{x:X2}"] = Alpha(bg.Bg, x);
            res[$"BgA{x:X2}Brush"] = new SolidColorBrush(Alpha(bg.Bg, x));
        }
        foreach (var x in new byte[] { 0x00, 0x20, 0x99, 0xF2, 0xFF })
        {
            res[$"SurfaceA{x:X2}"] = Alpha(bg.Surface, x);
            res[$"SurfaceA{x:X2}Brush"] = new SolidColorBrush(Alpha(bg.Surface, x));
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The accent as used on this background: on Light, bright ones are darkened so accent text and outlines stay
    /// readable, and White becomes graphite (white on white would vanish).
    /// </summary>
    public static Color ForBackground(Accent accent, Background bg)
    {
        if (!bg.Light) return accent.Color;
        if (accent.Key == "white") return C("#2B3138");
        return Luminance(accent.Color) > 0.3 ? Mix(accent.Color, Colors.Black, 0.3) : accent.Color;
    }

    private static double Luminance(Color a)
    {
        double L(byte c) { double v = c / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * L(a.R) + 0.7152 * L(a.G) + 0.0722 * L(a.B);
    }

    /// <summary>Dark text on light accents, white on dark ones. Public for tests.</summary>
    public static Color OnColor(Color a)
    {
        double L(byte c) { double v = c / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        double lum = 0.2126 * L(a.R) + 0.7152 * L(a.G) + 0.0722 * L(a.B);
        return lum > 0.33 ? Color.Parse("#0A0D10") : Colors.White;
    }

    public static Color Alpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
    public static Color Mix(Color a, Color b, double t) =>
        Color.FromArgb(255, (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    private static string Hex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static void Brush(Avalonia.Controls.IResourceDictionary res, string key, Color c)
    {
        if (res.TryGetValue(key, out var o) && o is SolidColorBrush b) b.Color = c;
        else res[key] = new SolidColorBrush(c);
    }
}
