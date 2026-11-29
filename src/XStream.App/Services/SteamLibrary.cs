using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using XStream.Core.Steam;
using XStream.Player;

namespace XStream.App.Services;

/// <summary>
/// "Add to Steam": Vexel itself, a console or a game as a non-Steam game in Steam's library, with artwork drawn
/// here (Vexel's icon, or the game's art) so the tile doesn't come up blank. The file work is in
/// <see cref="SteamShortcuts"/>; this decides what each shortcut is called and starts with, and draws its pictures.
/// </summary>
public static class SteamLibrary
{
    /// <summary>The program Steam should start: `flatpak` for the Flathub build (the program inside the sandbox isn't
    /// on the host's paths; see <see cref="LaunchPrefix"/>), the AppImage on Linux (the program inside it runs from a
    /// temporary mount that changes every launch), else this program. Null when running under `dotnet`.</summary>
    public static string? ProgramPath =>
        Updater.Flatpak is not null ? "/usr/bin/flatpak"
        : Updater.AppImage is { } image ? image
        : Environment.ProcessPath is { } exe && !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? exe : null;

    /// <summary>What goes before a shortcut's own options: `run <app id>` for the Flathub build, else nothing.</summary>
    public static string LaunchPrefix => Updater.Flatpak is { } id ? "run " + id : "";

    /// <summary>Vexel itself (no launch options: it opens in couch mode from Big Picture or Game Mode by itself).</summary>
    public static Task<string> AddVexelAsync() => AddAsync("Vexel", "", null, "Xbox remote play");

    /// <summary>A console: straight into a stream of it.</summary>
    public static Task<string> AddConsoleAsync(string console) =>
        AddAsync($"{console} (Vexel)", LaunchArgs.ForConsole(console), null, "Stream your Xbox");

    /// <summary>A game installed on a console: Steam starts it on the console and streams it.</summary>
    public static Task<string> AddGameAsync(string console, string productId, string name, string? artPath) =>
        AddAsync(name, LaunchArgs.ForGame(console, productId), artPath, "on " + console);

    /// <summary>An Xbox Cloud Gaming game.</summary>
    public static Task<string> AddCloudAsync(string titleId, string name, string? artPath) =>
        AddAsync(name, "--cloud " + titleId.Trim(), artPath, "Xbox Cloud Gaming");

    private static async Task<string> AddAsync(string name, string options, string? artPath, string tagline)
    {
        if (ProgramPath is not { } exe) return "Can't add to Steam from a development build: run an installed copy of Vexel.";
        SteamArtwork? art = null;
        try { art = await DrawAsync(name, tagline, artPath); }
        catch { /* the shortcut still works without pictures */ }
        var shortcut = new SteamShortcut(name, exe, (LaunchPrefix + " " + options).Trim());
        return await Task.Run(() => SteamShortcuts.AddEverywhere(shortcut, art));
    }

    // ---- Artwork -----------------------------------------------------------------------------------------

    private static readonly Color Bg = Color.Parse("#0C0E12"), Accent = Color.Parse("#3DDC97");

    /// <summary>The portrait, wide, banner and icon pictures (UI thread: they're drawn with Avalonia).</summary>
    private static async Task<SteamArtwork> DrawAsync(string name, string tagline, string? artPath)
    {
        using var icon = LoadIcon();
        Bitmap? art = null;
        if (artPath is not null && File.Exists(artPath))
            art = await Task.Run(() => { using var f = File.OpenRead(artPath); return Bitmap.DecodeToWidth(f, 1920); });
        try
        {
            return new SteamArtwork(
                Portrait: Render(Card(600, 900, name, tagline, art, icon, portrait: true), 600, 900),
                Wide: Render(Card(920, 430, name, tagline, art, icon, portrait: false), 920, 430),
                Hero: Render(Hero(art, icon), 1920, 620),
                Logo: art is null ? Render(Logo(name, icon), 1200, 400) : null, // games: Steam shows the art and name itself
                Icon: icon is null ? null : Render(new Image { Source = icon, Width = 256, Height = 256 }, 256, 256));
        }
        finally { art?.Dispose(); }
    }

    private static Bitmap? LoadIcon()
    {
        try
        {
            using var s = typeof(SteamLibrary).Assembly.GetManifestResourceStream("dock-icon.png");
            return s is null ? null : new Bitmap(s);
        }
        catch { return null; }
    }

    /// <summary>A capsule: the game's art filling it with its name along the bottom, or Vexel's icon and the name.</summary>
    private static Control Card(int w, int h, string name, string tagline, Bitmap? art, Bitmap? icon, bool portrait)
    {
        var root = new Panel { Width = w, Height = h, Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#1A2A24"), 0), new GradientStop(Bg, 1) },
        } };
        if (art is not null)
        {
            root.Children.Add(new Image { Source = art, Stretch = Stretch.UniformToFill });
            root.Children.Add(new Border { Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#00000000"), portrait ? 0.45 : 0.4), new GradientStop(Color.Parse("#F00C0E12"), 1) },
            } });
            if (portrait)
                root.Children.Add(Text(name, 54, w - 80, bottom: 96));
            root.Children.Add(new TextBlock
            {
                Text = "VEXEL  ·  " + tagline.ToUpperInvariant(), FontSize = portrait ? 22 : 20, FontWeight = FontWeight.SemiBold,
                Foreground = new SolidColorBrush(Accent), LetterSpacing = 1.5, Margin = new Thickness(40, 0, 40, portrait ? 44 : 28),
                VerticalAlignment = VerticalAlignment.Bottom, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            return root;
        }
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Spacing = portrait ? 28 : 14 };
        if (icon is not null) stack.Children.Add(new Image { Source = icon, Width = portrait ? 300 : 180, Height = portrait ? 300 : 180 });
        stack.Children.Add(new TextBlock { Text = name, FontSize = portrait ? 64 : 52, FontWeight = FontWeight.Bold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = w - 80 });
        stack.Children.Add(new TextBlock { Text = tagline, FontSize = portrait ? 30 : 24, Foreground = new SolidColorBrush(Color.Parse("#8E98A5")),
            HorizontalAlignment = HorizontalAlignment.Center });
        root.Children.Add(stack);
        return root;
    }

    private static TextBlock Text(string text, double size, double maxWidth, double bottom) => new()
    {
        Text = text, FontSize = size, FontWeight = FontWeight.Bold, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
        MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = maxWidth,
        Margin = new Thickness(40, 0, 40, bottom), VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// <summary>The banner: the game's art, else Vexel's dark green with its icon to one side.</summary>
    private static Control Hero(Bitmap? art, Bitmap? icon)
    {
        var root = new Panel { Width = 1920, Height = 620, Background = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Bg, 0), new GradientStop(Color.Parse("#12352A"), 1) },
        } };
        if (art is not null) root.Children.Add(new Image { Source = art, Stretch = Stretch.UniformToFill });
        else if (icon is not null) root.Children.Add(new Image { Source = icon, Width = 520, Height = 520, Opacity = 0.35,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 160, 0) });
        return root;
    }

    /// <summary>The logo Steam puts over the banner: icon and name on a clear background.</summary>
    private static Control Logo(string name, Bitmap? icon)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 36, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        if (icon is not null) row.Children.Add(new Image { Source = icon, Width = 220, Height = 220 });
        row.Children.Add(new TextBlock { Text = name, FontSize = 120, FontWeight = FontWeight.Bold, Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 900, TextTrimming = TextTrimming.CharacterEllipsis });
        return new Panel { Width = 1200, Height = 400, Children = { row } };
    }

    /// <summary>Draw a control that isn't on screen into a PNG of that size.</summary>
    private static byte[] Render(Control c, int w, int h)
    {
        c.Measure(new Size(w, h));
        c.Arrange(new Rect(0, 0, w, h));
        using var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        rtb.Render(c);
        using var ms = new MemoryStream();
        rtb.Save(ms);
        return ms.ToArray();
    }
}
