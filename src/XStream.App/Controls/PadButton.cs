using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using XStream.App.ViewModels;

namespace XStream.App.Controls;

/// <summary>
/// A controller button drawn as the controller prints it, next to what it does ("Close [B]"): a round badge with the face
/// button's own colour and letter (Xbox A B X Y, PlayStation ✕ ○ □ △), a pill for LB / RB (L1 / R1), and the View / Menu
/// symbols. Follows the controller that's connected (<see cref="PadGlyphs.Current"/>). Instead of "(B)" in brackets.
/// </summary>
public sealed class PadButton : Border
{
    public static readonly StyledProperty<string> ButtonProperty = AvaloniaProperty.Register<PadButton, string>(nameof(Button), "B");
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<PadButton, double>(nameof(Size), 22);

    /// <summary>A, B, X, Y, LB, RB, View or Menu (Xbox names; drawn as the connected controller prints them).</summary>
    public string Button { get => GetValue(ButtonProperty); set => SetValue(ButtonProperty, value); }
    /// <summary>The badge's height.</summary>
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    public PadButton()
    {
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
        PadGlyphs.Current.PropertyChanged += (_, _) => Build();
        Build();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ButtonProperty || change.Property == SizeProperty) Build();
    }

    private void Build()
    {
        var g = PadGlyphs.Current;
        double d = Size;
        Height = d;
        MinWidth = d;
        CornerRadius = new CornerRadius(d / 2);
        Background = Res("Surface3") ?? new SolidColorBrush(Color.Parse("#2A303A"));
        Padding = default;
        Avalonia.Automation.AutomationProperties.SetName(this, g.Label(Button));
        switch (Button)
        {
            case "View" or "Menu":
                Width = d;
                var icon = new PathIcon { Width = d * 0.5, Height = d * 0.5, Foreground = Res("Text"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                if (Application.Current?.TryGetResource(Button == "View" ? "Icon.PadView" : "Icon.PadMenu", null, out var geo) == true && geo is Geometry gm) icon.Data = gm;
                Child = icon;
                break;
            case "LB" or "RB" or "LT" or "RT":
                Width = double.NaN;
                Padding = new Thickness(d * 0.36, 0);
                Child = Text(g.Label(Button), d * 0.46, Res("Text"));
                break;
            default:
                Width = d;
                var brush = Button switch { "A" => g.AColor, "X" => g.XColor, "Y" => g.YColor, _ => g.BColor };
                Child = Text(g.Label(Button), d * 0.56, brush);
                break;
        }
    }

    private static TextBlock Text(string s, double size, IBrush? brush) => new()
    {
        Text = s, FontSize = size, FontWeight = FontWeight.Bold, Foreground = brush,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private static IBrush? Res(string key) => Application.Current?.TryGetResource(key, null, out var v) == true ? v as IBrush : null;
}
