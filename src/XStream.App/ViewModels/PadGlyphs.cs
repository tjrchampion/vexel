using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using XStream.Core.Input;

namespace XStream.App.ViewModels;

/// <summary>
/// The controller's own button names and colours for the launcher's hints, following the connected controller: an Xbox
/// (or other) controller's A B X Y and Menu, a PlayStation controller's ✕ ○ □ △ and Options (the stream overlay's own
/// hints use the same names: StreamOverlay.ButtonName). One instance (<see cref="Current"/>), set by the shell.
/// </summary>
public sealed partial class PadGlyphs : ObservableObject
{
    public static PadGlyphs Current { get; } = new();

    [ObservableProperty] public partial PadKind Kind { get; set; }
    partial void OnKindChanged(PadKind value) => OnPropertyChanged(string.Empty);

    private bool Ps => Kind == PadKind.PlayStation;
    public bool IsPlayStation => Ps;
    public bool IsSwitch => Kind == PadKind.Switch;
    /// <summary>The Xbox-shaped drawing: Xbox controllers and anything that isn't PlayStation or Switch.</summary>
    public bool IsXboxShape => !Ps && !IsSwitch;

    /// <summary>A button's short Xbox label as this controller prints it (A ✕, LB L1, Menu Options, Xbox PS…).</summary>
    public string Label(string xbox) => xbox == "Xbox" ? (Ps ? "PS" : IsSwitch ? "\u2302" : "Xbox") : Name(xbox);
    private string Name(string xbox) => XStream.Player.StreamOverlay.ButtonName(xbox, Kind);

    public string A => Name("A");
    public string B => Name("B");
    public string X => Name("X");
    public string Y => Name("Y");
    public string LB => Name("LB");
    public string RB => Name("RB");
    public string View => Name("View");
    /// <summary>"Menu" or "Options".</summary>
    public string Menu => Name("Menu");

    // The face buttons' colours as printed: Xbox A green, B red, X blue, Y yellow; PlayStation ✕ blue, ○ red, □ pink, △ green.
    // (Switch Pro's are plain: white.)
    public IBrush AColor => Brush(IsSwitch ? 0xECEEF1 : Ps ? 0x7DA6FF : 0x3DDC97);
    public IBrush BColor => Brush(IsSwitch ? 0xECEEF1 : 0xFF6B6B);
    public IBrush XColor => Brush(IsSwitch ? 0xECEEF1 : Ps ? 0xF08CC8 : 0x6AB0FF);
    public IBrush YColor => Brush(IsSwitch ? 0xECEEF1 : Ps ? 0x3DDC97 : 0xF5B841);

    /// <summary>"(B)" / "(○)": a button's name in brackets, after a button's label.</summary>
    public string BackKey => $"({B})";
    public string MenuKey => $"({Menu})";

    private static IBrush Brush(int rgb) => new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}
