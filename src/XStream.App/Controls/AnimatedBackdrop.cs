using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AppTheme = XStream.App.Services.Theme;

namespace XStream.App.Controls;

/// <summary>
/// Couch mode's moving backgrounds, drawn live in the theme's colours (no video files): Aurora (slow drifting light),
/// Waves (flowing ribbons, like the logo's), Drift (floating soft particles), Grid (a horizon grid gliding toward you)
/// and Rings (pulses spreading out, like the logo's signal). 30 frames a second, and paused (<see cref="Paused"/>)
/// whenever nobody's looking: a game or stream playing, or Vexel not in front.
/// </summary>
public sealed class AnimatedBackdrop : Control
{
    public static readonly StyledProperty<string> KindProperty = AvaloniaProperty.Register<AnimatedBackdrop, string>(nameof(Kind), "aurora");
    public static readonly StyledProperty<bool> PausedProperty = AvaloniaProperty.Register<AnimatedBackdrop, bool>(nameof(Paused));

    /// <summary>"aurora", "waves", "drift", "grid" or "rings".</summary>
    public string Kind { get => GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public bool Paused { get => GetValue(PausedProperty); set => SetValue(PausedProperty, value); }

    /// <summary>The moving kinds, with their names, for Settings.</summary>
    public static readonly IReadOnlyList<(string Key, string Name)> Kinds =
        [("aurora", "Aurora"), ("waves", "Waves"), ("drift", "Drift"), ("grid", "Grid"), ("rings", "Rings")];

    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private double _pausedAt = -1, _offset;
    private bool _looping;
    private TimeSpan _last;
    /// <summary>Seconds of animation (stands still while paused). Settable for screenshots.</summary>
    public double? FixedTime { get; set; }

    static AnimatedBackdrop()
    {
        AffectsRender<AnimatedBackdrop>(KindProperty, PausedProperty);
        PausedProperty.Changed.AddClassHandler<AnimatedBackdrop>((b, _) => b.OnPausedChanged());
    }

    public AnimatedBackdrop()
    {
        IsHitTestVisible = false;
        AppTheme.Changed += InvalidateVisual;
    }

    private double Time => FixedTime ?? (_pausedAt >= 0 ? _pausedAt : _clock.Elapsed.TotalSeconds - _offset);

    private void OnPausedChanged()
    {
        if (Paused) _pausedAt = _clock.Elapsed.TotalSeconds - _offset;
        else if (_pausedAt >= 0) { _offset = _clock.Elapsed.TotalSeconds - _pausedAt; _pausedAt = -1; Loop(); }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _looping = false;
    }

    private void Loop()
    {
        if (_looping || TopLevel.GetTopLevel(this) is not { } top) return;
        _looping = true;
        top.RequestAnimationFrame(Frame);
    }

    private void Frame(TimeSpan now)
    {
        if (Paused || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } top) { _looping = false; if (!Paused && IsEffectivelyVisible) DispatcherLater(); return; }
        if (now - _last >= TimeSpan.FromMilliseconds(32)) { _last = now; InvalidateVisual(); } // ~30 fps
        top.RequestAnimationFrame(Frame);
    }

    /// <summary>Hidden for a moment (another page in front): look again shortly.</summary>
    private void DispatcherLater() => Avalonia.Threading.DispatcherTimer.RunOnce(Loop, TimeSpan.FromSeconds(1));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible) Loop();
    }

    public override void Render(DrawingContext ctx)
    {
        var size = Bounds.Size;
        if (size.Width < 1 || size.Height < 1) return;
        double t = Time;
        var bg = AppTheme.BgColor;
        var a = AppTheme.AccentColor;
        ctx.FillRectangle(new SolidColorBrush(bg), new Rect(size));
        switch (Kind)
        {
            case "waves": Waves(ctx, size, t, a); break;
            case "drift": Drift(ctx, size, t, a); break;
            case "grid": Grid(ctx, size, t, a); break;
            case "rings": Rings(ctx, size, t, a); break;
            default: Aurora(ctx, size, t, a); break;
        }
    }

    // ---- The kinds ----

    private static void Aurora(DrawingContext ctx, Size s, double t, Color a)
    {
        Color[] colours = [a, Hue(a, 38), Hue(a, -42), AppTheme.Mix(a, Colors.White, 0.25)];
        for (int i = 0; i < colours.Length; i++)
        {
            double k = 0.045 + i * 0.013, p = i * 1.7;
            var c = new Point(s.Width * (0.5 + 0.38 * Math.Sin(t * k + p)), s.Height * (0.45 + 0.32 * Math.Sin(t * k * 1.3 + p * 2.1)));
            double r = s.Width * (0.42 + 0.08 * Math.Sin(t * 0.07 + i));
            Glow(ctx, c, r, colours[i], AppTheme.IsLight ? 0.55 : 0.62);
        }
    }

    private static void Waves(DrawingContext ctx, Size s, double t, Color a)
    {
        for (int i = 0; i < 5; i++)
        {
            var colour = i % 2 == 0 ? a : Hue(a, 30);
            double baseY = s.Height * (0.48 + i * 0.085), amp = s.Height * (0.05 + i * 0.01), f = 2 * Math.PI / s.Width * (1.1 + i * 0.25);
            double speed = 0.18 + i * 0.05, phase = i * 1.3;
            var g = new StreamGeometry();
            using (var gc = g.Open())
            {
                for (int x = 0; x <= 64; x++)
                {
                    double px = s.Width * x / 64;
                    double py = baseY + amp * Math.Sin(px * f + t * speed + phase) + amp * 0.35 * Math.Sin(px * f * 2.3 - t * speed * 0.7);
                    if (x == 0) gc.BeginFigure(new Point(px, py), true); else gc.LineTo(new Point(px, py));
                }
                gc.LineTo(new Point(s.Width, s.Height));
                gc.LineTo(new Point(0, s.Height));
                gc.EndFigure(true);
            }
            var fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(AppTheme.Alpha(colour, P(0x60)), 0), new GradientStop(AppTheme.Alpha(colour, 0x00), 0.7) },
            };
            ctx.DrawGeometry(fill, new Pen(new SolidColorBrush(AppTheme.Alpha(colour, P(0xD0))), 3), g);
        }
    }

    private static void Drift(DrawingContext ctx, Size s, double t, Color a)
    {
        var rng = new Random(11);
        for (int i = 0; i < 46; i++)
        {
            double x0 = rng.NextDouble(), y0 = rng.NextDouble(), r = 8 + Math.Pow(rng.NextDouble(), 2.2) * 90;
            double speed = 0.004 + rng.NextDouble() * 0.012, sway = rng.NextDouble() * 0.04, ph = rng.NextDouble() * 6.3;
            double y = ((y0 - t * speed) % 1 + 1) % 1;
            double x = x0 + sway * Math.Sin(t * 0.2 + ph);
            var colour = rng.NextDouble() < 0.6 ? a : Hue(a, rng.NextDouble() < 0.5 ? 35 : -35);
            double twinkle = 0.55 + 0.45 * Math.Sin(t * (0.3 + rng.NextDouble() * 0.5) + ph);
            Glow(ctx, new Point(x * s.Width, (y * 1.2 - 0.1) * s.Height), r, colour, (AppTheme.IsLight ? 0.6 : 0.55) * twinkle);
        }
    }

    private static void Grid(DrawingContext ctx, Size s, double t, Color a)
    {
        double horizon = s.Height * 0.52, cx = s.Width / 2;
        Glow(ctx, new Point(cx, horizon), s.Width * 0.4, a, AppTheme.IsLight ? 0.5 : 0.55); // light on the horizon
        // Lines running toward the horizon.
        for (int i = -14; i <= 14; i++)
        {
            double xb = cx + i * s.Width * 0.09;
            var pen = new Pen(new SolidColorBrush(AppTheme.Alpha(a, P(0x80))), 2.2);
            ctx.DrawLine(pen, new Point(cx + (xb - cx) * 0.02, horizon), new Point(xb, s.Height));
        }
        // Lines across, coming closer.
        double move = t * 0.12 % 1;
        for (int i = 0; i < 16; i++)
        {
            double d = (i + move) / 16; // 0 at the horizon, 1 at the bottom
            double y = horizon + (s.Height - horizon) * Math.Pow(d, 2.2);
            byte alpha = (byte)(Math.Clamp(d * 1.6, 0, 1) * P(0xC0));
            ctx.DrawLine(new Pen(new SolidColorBrush(AppTheme.Alpha(a, alpha)), 2), new Point(0, y), new Point(s.Width, y));
        }
        // And a faint mirror above, fading up.
        var fade = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(AppTheme.Alpha(Hue(a, -30), 0x00), 0), new GradientStop(AppTheme.Alpha(Hue(a, -30), P(0x38)), 1) },
        };
        ctx.FillRectangle(fade, new Rect(0, 0, s.Width, horizon));
    }

    private static void Rings(DrawingContext ctx, Size s, double t, Color a)
    {
        var c = new Point(s.Width * 0.72, s.Height * 0.42);
        double max = s.Width * 0.75, gap = max / 7;
        Glow(ctx, c, s.Width * 0.26, a, AppTheme.IsLight ? 0.5 : 0.58);
        for (int i = 0; i < 7; i++)
        {
            double r = (t * 38 + i * gap) % max;
            double fade = 1 - r / max;
            ctx.DrawEllipse(null, new Pen(new SolidColorBrush(AppTheme.Alpha(i % 2 == 0 ? a : Hue(a, 30), (byte)(fade * fade * P(0xF0)))), 5), c, r, r);
        }
    }

    // ---- Helpers ----

    /// <summary>An opacity made a little stronger on Light, where colour on a pale background reads softer.</summary>
    private static byte P(int alpha) => (byte)Math.Min(255, AppTheme.IsLight ? alpha * 1.25 : alpha);

    /// <summary>A soft round light.</summary>
    private static void Glow(DrawingContext ctx, Point c, double r, Color colour, double strength)
    {
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative), GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative), RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(AppTheme.Alpha(colour, (byte)(255 * strength)), 0),
                new GradientStop(AppTheme.Alpha(colour, (byte)(255 * strength * 0.5)), 0.4),
                new GradientStop(AppTheme.Alpha(colour, 0), 1),
            },
        };
        ctx.DrawEllipse(brush, null, c, r, r);
    }

    /// <summary>The colour turned round the colour wheel (degrees), for companions to the accent.</summary>
    private static Color Hue(Color c, double degrees)
    {
        var hsl = c.ToHsl();
        return new HslColor(1, (hsl.H + degrees + 360) % 360, hsl.S, hsl.L).ToRgb();
    }
}
