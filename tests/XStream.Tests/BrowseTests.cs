using XStream.Core.Config;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>"Browse Vexel": the stream goes to the mini player and the launcher has the controller until you come back.</summary>
static class BrowseTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static GamepadState[] Pad(GamepadButtons b) => [new GamepadState(0, b, 0, 0, 0, 0, 0, 0)];

    /// <summary>Puts the overlay in the mini player as the window would (tests have no window).</summary>
    private static void AsMini(StreamOverlay ov) =>
        typeof(StreamOverlay).GetField("_mini", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(ov, true);

    public static readonly (string, Action)[] All =
    [
        ("Browse Vexel: with the launcher's focus on the mini player it shows a green ring and \"A Back to game\"", () =>
        {
            var ov = new StreamOverlay("Living Room", new AppSettings(), false);
            ov.GoAway(browse: true);
            AsMini(ov);
            var px = new byte[StreamOverlay.CanvasWidth * StreamOverlay.CanvasHeight * 4];
            int W = StreamOverlay.CanvasWidth;
            (byte R, byte G, byte B, byte A) At(int x, int y) { int i = (y * W + x) * 4; return (px[i], px[i + 1], px[i + 2], px[i + 3]); }
            ov.SetPipFocus(true);
            True(ov.Visible, "something to draw");
            ov.Render(px, W * 4);
            var edge = At(W / 2, 30);
            True(edge.G > 0xC0 && edge.R < 0x60 && edge.A > 0xC0, $"green ring at the top edge ({edge})");
            var pill = At(W / 2, StreamOverlay.CanvasHeight - 90 - 20);
            True(pill.G > 0xC0 && pill.A > 0xC0, $"the green label near the bottom ({pill})");
            if (Environment.GetEnvironmentVariable("XSTREAM_TEST_SAVE") is { Length: > 0 } dir)
            {
                // A picture of the focused look alone (without the "Browsing Vexel" notice still showing), for the docs.
                var hidden = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                typeof(StreamOverlay).GetField("_toastUntilMs", hidden)!.SetValue(ov, 0.0);
                typeof(StreamOverlay).GetField("_toast", hidden)!.SetValue(ov, null);
                Array.Clear(px);
                ov.Render(px, W * 4);
                using var bmp = new SkiaSharp.SKBitmap(new SkiaSharp.SKImageInfo(W, StreamOverlay.CanvasHeight, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));
                System.Runtime.InteropServices.Marshal.Copy(px, 0, bmp.GetPixels(), px.Length);
                using var f = File.Create(Path.Combine(dir, "pip-focus.png"));
                bmp.Encode(f, SkiaSharp.SKEncodedImageFormat.Png, 90);
            }
            ov.SetPipFocus(false);
            Array.Clear(px);
            ov.Render(px, W * 4);
            True(At(W / 2, StreamOverlay.CanvasHeight - 30).A == 0, "focus gone: no ring");
            ov.ComeBack();
        }),
        ("Browse Vexel: it's in the stream menu; while browsing the launcher has the controller", () =>
        {
            var ov = new StreamOverlay("Living Room", new AppSettings(), false);
            True(ov.MenuLabels.Contains("Browse Vexel"), "Browse Vexel is in the menu");
            Eq(false, ov.OnPad(Pad(GamepadButtons.A)), "playing: A goes to the game");
            ov.GoAway(browse: true);
            True(ov.Browsing && ov.Away && ov.HoldsInput, "browsing holds the input");
            Eq(true, ov.OnPad(Pad(GamepadButtons.A)), "browsing: the game gets nothing");
            Eq(true, ov.OnPad(Pad(GamepadButtons.Menu)), "Menu alone is the launcher's (it goes back from there)");
        }),
        ("Browse Vexel: View + Menu comes back, and the game doesn't see those buttons until they're let go", () =>
        {
            var ov = new StreamOverlay("Living Room", new AppSettings(), false);
            int cameBack = 0;
            ov.CameBack += () => cameBack++;
            ov.GoAway(browse: true);
            Eq(true, ov.OnPad(Pad(GamepadButtons.View | GamepadButtons.Menu)), "the chord itself");
            True(!ov.Away && !ov.Browsing, "back in the game");
            Eq(1, cameBack, "the launcher is told");
            Eq(true, ov.OnPad(Pad(GamepadButtons.View | GamepadButtons.Menu)), "still held: swallowed");
            Eq(true, ov.OnPad(Pad(GamepadButtons.Menu)), "half let go: still swallowed");
            Eq(false, ov.OnPad(Pad(GamepadButtons.None)), "let go");
            Eq(false, ov.OnPad(Pad(GamepadButtons.A)), "A plays again");
            True(!ov.MenuOpen, "the stream menu didn't open");
        }),
        ("More settings… is unchanged: away (not browsing), View + Menu does nothing, coming back works", () =>
        {
            var ov = new StreamOverlay("Living Room", new AppSettings(), false);
            ov.GoAway();
            True(ov.Away && !ov.Browsing, "away, not browsing");
            Eq(true, ov.OnPad(Pad(GamepadButtons.View | GamepadButtons.Menu)), "the launcher has the controller");
            True(ov.Away, "still away: Settings closes from the launcher");
            ov.ComeBack();
            True(!ov.Away, "back");
        }),
    ];
}
