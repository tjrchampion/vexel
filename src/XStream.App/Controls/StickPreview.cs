using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using XStream.Core.Input;

namespace XStream.App.Controls;

/// <summary>
/// A stick seen from above: the deadzone (inner ring), where full speed starts (outer ring), and two dots: grey where
/// the controller's stick is, green where the console's ends up after the deadzones and curve.
/// </summary>
public sealed class StickPlot : Control
{
    public static readonly StyledProperty<StickShape> ShapeProperty = AvaloniaProperty.Register<StickPlot, StickShape>(nameof(Shape), StickShape.Default);
    public static readonly StyledProperty<double> RawXProperty = AvaloniaProperty.Register<StickPlot, double>(nameof(RawX));
    public static readonly StyledProperty<double> RawYProperty = AvaloniaProperty.Register<StickPlot, double>(nameof(RawY));
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<StickPlot, bool>(nameof(Live));

    static StickPlot() => AffectsRender<StickPlot>(ShapeProperty, RawXProperty, RawYProperty, LiveProperty);

    public StickShape Shape { get => GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    public double RawX { get => GetValue(RawXProperty); set => SetValue(RawXProperty, value); }
    public double RawY { get => GetValue(RawYProperty); set => SetValue(RawYProperty, value); }
    /// <summary>A controller is connected (the dots are drawn).</summary>
    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    internal static Color AccentColor => XStream.App.Services.Theme.AccentColor;

    public override void Render(DrawingContext ctx)
    {
        var b = Bounds;
        double r = Math.Min(b.Width, b.Height) / 2 - 6;
        if (r < 10) return;
        var c = new Point(b.Width / 2, b.Height / 2);
        var s = Shape;
        ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#12161B")), new Pen(new SolidColorBrush(Color.Parse("#3A434F")), 1.5), c, r, r);
        var dash = new Pen(new SolidColorBrush(XStream.App.Services.Theme.FaintColor), 1, new DashStyle([3, 3], 0));
        ctx.DrawLine(dash, new Point(c.X - r, c.Y), new Point(c.X + r, c.Y));
        ctx.DrawLine(dash, new Point(c.X, c.Y - r), new Point(c.X, c.Y + r));
        // Deadzone: nothing happens inside it.
        if (s.Inner > 0) ctx.DrawEllipse(new SolidColorBrush(Color.FromArgb(60, 0xE5, 0x48, 0x4D)), null, c, r * s.Inner, r * s.Inner);
        // Full speed from the outer ring out.
        if (s.Outer < 1) ctx.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(150, AccentColor.R, AccentColor.G, AccentColor.B)), 1.25, new DashStyle([4, 3], 0)), c, r * s.Outer, r * s.Outer);
        if (!Live) return;
        float rx = (float)Math.Clamp(RawX, -1, 1), ry = (float)Math.Clamp(RawY, -1, 1);
        var (ox, oy) = s.Apply(rx, ry);
        var raw = new Point(c.X + rx * r, c.Y - ry * r);
        var outp = new Point(c.X + ox * r, c.Y - oy * r);
        ctx.DrawEllipse(new SolidColorBrush(XStream.App.Services.Theme.MutedColor), null, raw, 6, 6);
        ctx.DrawEllipse(new SolidColorBrush(AccentColor), new Pen(new SolidColorBrush(XStream.App.Services.Theme.BgColor), 2), outp, 7, 7);
    }
}

/// <summary>
/// The response curve: across, how far the stick is pushed; up, how far the console's stick goes. The diagonal is a
/// straight response for comparison; the dot is the stick now.
/// </summary>
public sealed class CurveGraph : Control
{
    public static readonly StyledProperty<StickShape> ShapeProperty = AvaloniaProperty.Register<CurveGraph, StickShape>(nameof(Shape), StickShape.Default);
    public static readonly StyledProperty<double> RawXProperty = AvaloniaProperty.Register<CurveGraph, double>(nameof(RawX));
    public static readonly StyledProperty<double> RawYProperty = AvaloniaProperty.Register<CurveGraph, double>(nameof(RawY));
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<CurveGraph, bool>(nameof(Live));

    static CurveGraph() => AffectsRender<CurveGraph>(ShapeProperty, RawXProperty, RawYProperty, LiveProperty);

    public StickShape Shape { get => GetValue(ShapeProperty); set => SetValue(ShapeProperty, value); }
    public double RawX { get => GetValue(RawXProperty); set => SetValue(RawXProperty, value); }
    public double RawY { get => GetValue(RawYProperty); set => SetValue(RawYProperty, value); }
    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    public override void Render(DrawingContext ctx)
    {
        var b = Bounds;
        const double pad = 6;
        double w = b.Width - pad * 2, h = b.Height - pad * 2;
        if (w < 20 || h < 20) return;
        Point P(double x, double y) => new(pad + x * w, pad + (1 - y) * h);
        ctx.DrawRectangle(new SolidColorBrush(Color.Parse("#12161B")), new Pen(new SolidColorBrush(Color.Parse("#3A434F")), 1.5), new Rect(pad, pad, w, h), 8, 8);
        ctx.DrawLine(new Pen(new SolidColorBrush(XStream.App.Services.Theme.FaintColor), 1, new DashStyle([3, 3], 0)), P(0, 0), P(1, 1));
        var s = Shape;
        if (s.Inner > 0) ctx.DrawRectangle(new SolidColorBrush(Color.FromArgb(50, 0xE5, 0x48, 0x4D)), null, new Rect(P(0, 1), P(s.Inner, 0)));
        var line = new StreamGeometry();
        using (var g = line.Open())
        {
            g.BeginFigure(P(0, 0), false);
            const int n = 96;
            for (int i = 1; i <= n; i++)
            {
                float m = i / (float)n;
                // Straight up at the edge of the deadzone when there's an anti-deadzone: draw the jump.
                if (s.AntiDeadzone > 0 && m > s.Inner && (i - 1) / (float)n <= s.Inner) g.LineTo(P(s.Inner, 0));
                g.LineTo(P(m, s.Response(m)));
            }
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(new SolidColorBrush(StickPlot.AccentColor), 2.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        if (!Live) return;
        float mag = (float)Math.Min(1, Math.Sqrt(RawX * RawX + RawY * RawY));
        ctx.DrawEllipse(new SolidColorBrush(StickPlot.AccentColor), new Pen(new SolidColorBrush(XStream.App.Services.Theme.BgColor), 2), P(mag, s.Response(mag)), 6, 6);
    }
}
