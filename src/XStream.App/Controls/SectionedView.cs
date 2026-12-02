using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace XStream.App.Controls;

/// <summary>A page with its sections down the left (Devices, Controls, Play together): which one shows. A section's button has its name in Tag.</summary>
public class SectionedView : UserControl
{
    public static readonly StyledProperty<string> SectionProperty = AvaloniaProperty.Register<SectionedView, string>(nameof(Section), "");
    public string Section { get => GetValue(SectionProperty); set => SetValue(SectionProperty, value); }
    protected override Type StyleKeyOverride => typeof(UserControl);
    protected void OnSection(object? sender, RoutedEventArgs e) { if (sender is Control { Tag: string s }) Section = s; }
}
