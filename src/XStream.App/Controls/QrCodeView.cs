using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using XStream.Core.Accounts;

namespace XStream.App.Controls;

/// <summary>
/// A QR code for <see cref="Text"/>: dark modules on a white card with the standard's quiet zone (4 modules), drawn
/// crisp at any size (whole pixels per module where it can). Phone cameras want dark on light, so it stays white in
/// the dark theme.
/// </summary>
public sealed class QrCodeView : Control
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<QrCodeView, string?>(nameof(Text));

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    private QrCode? _code;

    static QrCodeView() => AffectsRender<QrCodeView>(TextProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            try { _code = string.IsNullOrEmpty(Text) ? null : QrCode.Encode(Text, QrEcc.M); }
            catch (ArgumentException) { _code = null; }
        }
    }

    public override void Render(DrawingContext ctx)
    {
        double side = Math.Min(Bounds.Width, Bounds.Height);
        if (side <= 0) return;
        var card = new Rect((Bounds.Width - side) / 2, (Bounds.Height - side) / 2, side, side);
        ctx.DrawRectangle(Brushes.White, null, card, 12, 12);
        if (_code is not { } q) return;
        const int quiet = 4;
        int modules = q.Size + quiet * 2;
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        // Whole device pixels per module when there's room, so no module comes out blurred or a hairline thinner.
        double cell = Math.Floor(side * scaling / modules) / scaling;
        if (cell <= 0) cell = side / modules;
        double used = cell * modules;
        double x0 = card.X + (side - used) / 2 + quiet * cell, y0 = card.Y + (side - used) / 2 + quiet * cell;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
            for (int y = 0; y < q.Size; y++)
                for (int x = 0; x < q.Size; x++)
                {
                    if (!q[x, y]) continue;
                    // Runs of dark modules in a row as one rectangle: fewer seams between neighbours.
                    int run = 1;
                    while (x + run < q.Size && q[x + run, y]) run++;
                    double left = x0 + x * cell, top = y0 + y * cell;
                    g.BeginFigure(new Point(left, top), true);
                    g.LineTo(new Point(left + run * cell, top));
                    g.LineTo(new Point(left + run * cell, top + cell));
                    g.LineTo(new Point(left, top + cell));
                    g.EndFigure(true);
                    x += run - 1;
                }
        ctx.DrawGeometry(new SolidColorBrush(Color.FromRgb(0x0C, 0x0E, 0x12)), null, geometry);
    }
}
