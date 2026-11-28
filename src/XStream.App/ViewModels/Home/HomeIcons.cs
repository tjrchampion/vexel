using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

// In the ViewModels namespace so the Home view's vm: prefix reaches it.
namespace XStream.App.ViewModels;

/// <summary>Little converters for the Home page.</summary>
public static class HomeIcons
{
    /// <summary>An icon resource's key ("Icon.Pc") to its geometry.</summary>
    public static readonly IValueConverter ToGeometry = new FuncValueConverter<string?, Geometry?>(key =>
        key is not null && Application.Current?.TryGetResource(key, null, out var g) == true ? g as Geometry : null);

    public static readonly IValueConverter BoolToOpacity = new FuncValueConverter<bool, double>(b => b ? 1 : 0);

    /// <summary>Tall box art: the filling copy behind it is dimmed and blurred; wide art fills the tile as it is.</summary>
    public static readonly IValueConverter TallFillOpacity = new FuncValueConverter<bool, double>(tall => tall ? 0.45 : 1);
    public static readonly IValueConverter TallBlur = new FuncValueConverter<bool, double>(tall => tall ? 28 : 0);
}
