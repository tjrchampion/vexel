using SkiaSharp;
using XStream.Core.Input;
using XStream.Core.Video;
using XStream.Core.Xbox;

namespace XStream.Player;

/// <summary>
/// The on-screen touch controls (see <see cref="TouchControls"/>): drawn translucent under everything else, hidden
/// while the menu, typing or the reconnect screen is up (and in the mini player), and redrawn whenever a finger
/// presses or moves something.
/// </summary>
public sealed partial class StreamOverlay
{
    private TouchControls? _touch;

    /// <summary>Show these touch controls, and send the window's fingers to them.</summary>
    public void AttachTouch(TouchControls touch, VideoWindow? window = null)
    {
        _touch = touch;
        touch.Blocked = () => HoldsInput || _mini;
        touch.Changed += () => _dirty = true;
        if (window is not null) window.Touch = touch;
        _dirty = true;
    }

    /// <summary>The controls are on screen now (read under <see cref="_gate"/>).</summary>
    private bool TouchShown => _touch is { Shown: true } && !_mini;

    private static readonly SKColor TouchA = new(0x6C, 0xC2, 0x4A), TouchB = new(0xE5, 0x48, 0x4D), TouchX = new(0x3D, 0x8B, 0xFD), TouchY = new(0xF5, 0xB8, 0x41);

    private void DrawTouch(SKCanvas c)
    {
        if (_touch is not { Shown: true } touch) return;
        var v = touch.View();
        byte A(double a) => (byte)Math.Clamp(a * v.Opacity * 255, 0, 255);
        using var ring = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 3, Color = SKColors.White.WithAlpha(A(0.55)), IsAntialias = true };
        using var well = Fill(new SKColor(0x0C, 0x0E, 0x12, A(0.45)));
        using var lit = Fill(SKColors.White.WithAlpha(A(0.5)));
        foreach (var k in v.Controls)
        {
            bool held = (v.Held & k.Bits) != 0 && k.Bits != 0;
            switch (k.Kind)
            {
                case TouchKind.Stick:
                {
                    float sx = k.Stick == 0 ? v.LeftX : v.RightX, sy = k.Stick == 0 ? v.LeftY : v.RightY;
                    bool moving = sx != 0 || sy != 0;
                    c.DrawCircle(k.X, k.Y, k.R, well);
                    c.DrawCircle(k.X, k.Y, k.R, ring);
                    using var knob = Fill(SKColors.White.WithAlpha(A(moving ? 0.75 : 0.45)));
                    c.DrawCircle(k.X + sx * k.R * 0.6f, k.Y - sy * k.R * 0.6f, k.R * 0.42f, knob);
                    break;
                }
                case TouchKind.DPad:
                {
                    float arm = k.R * 0.42f, len = k.R;
                    c.DrawCircle(k.X, k.Y, k.R, well);
                    void Arm(GamepadButtons dir, float dx, float dy)
                    {
                        var r = dx != 0
                            ? new SKRect(k.X + Math.Min(0, dx * len), k.Y - arm / 2, k.X + Math.Max(0, dx * len), k.Y + arm / 2)
                            : new SKRect(k.X - arm / 2, k.Y + Math.Min(0, dy * len), k.X + arm / 2, k.Y + Math.Max(0, dy * len));
                        r.Inflate(-4, -4);
                        bool on = (v.Held & (uint)dir) != 0;
                        using var p = Fill(SKColors.White.WithAlpha(A(on ? 0.8 : 0.35)));
                        c.DrawRoundRect(r, 8, 8, p);
                    }
                    Arm(GamepadButtons.DPadUp, 0, -1); Arm(GamepadButtons.DPadDown, 0, 1);
                    Arm(GamepadButtons.DPadLeft, -1, 0); Arm(GamepadButtons.DPadRight, 1, 0);
                    break;
                }
                default:
                {
                    var color = k.Label switch { "A" => TouchA, "B" => TouchB, "X" => TouchX, "Y" => TouchY, _ => SKColors.White };
                    bool face = k.Label is "A" or "B" or "X" or "Y";
                    // A B X Y: dark with a coloured ring and letter, filled with their colour while pressed.
                    using var fill = Fill(face && held ? color.WithAlpha(A(1)) : new SKColor(0x0C, 0x0E, 0x12, A(held ? 0.2 : 0.45)));
                    using var faceRing = new SKPaint { Style = SKPaintStyle.Stroke, StrokeWidth = 4, Color = color.WithAlpha(A(0.9)), IsAntialias = true };
                    if (k.IsRect)
                    {
                        var r = new SKRect(k.X - k.W / 2, k.Y - k.H / 2, k.X + k.W / 2, k.Y + k.H / 2);
                        c.DrawRoundRect(r, k.H / 2, k.H / 2, fill);
                        if (held) c.DrawRoundRect(r, k.H / 2, k.H / 2, lit);
                        c.DrawRoundRect(r, k.H / 2, k.H / 2, ring);
                    }
                    else
                    {
                        c.DrawCircle(k.X, k.Y, k.R, fill);
                        if (held && !face) c.DrawCircle(k.X, k.Y, k.R, lit);
                        c.DrawCircle(k.X, k.Y, k.R, face ? faceRing : ring);
                    }
                    float size = k.Label.Length == 1 ? k.R * 0.9f : Math.Min(k.IsRect ? k.H : k.R * 2, 64) * 0.42f;
                    using var f = Font(Bold, size, (face && !held ? color : SKColors.White).WithAlpha(A(held ? 1 : 0.9)));
                    float w = f.MeasureText(k.Label);
                    c.DrawText(k.Label, k.X - w / 2, k.Y + size * 0.36f, f);
                    break;
                }
            }
        }
    }
}
