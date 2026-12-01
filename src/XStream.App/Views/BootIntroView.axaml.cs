using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using XStream.Core.Audio;

namespace XStream.App.Views;

/// <summary>
/// The startup animation (about 2.2 s): the tile springs in, the play mark pops, the two waves appear one after the
/// other with the sound's bell notes, a sheen crosses the tile, "Vexel" rises underneath, then it all fades away.
/// </summary>
public partial class BootIntroView : UserControl
{
    private const double Total = 2.25, FadeFrom = 1.8;
    private DispatcherTimer? _timer;
    private System.Diagnostics.Stopwatch? _clock;
    private bool _done;
    /// <summary>Once it's gone (finished or skipped).</summary>
    public event Action? Finished;

    public BootIntroView()
    {
        InitializeComponent();
        Wave1.RenderTransformOrigin = new RelativePoint(87, 128, RelativeUnit.Absolute);
        Wave2.RenderTransformOrigin = new RelativePoint(83, 128, RelativeUnit.Absolute);
        Play.RenderTransformOrigin = new RelativePoint(105, 128, RelativeUnit.Absolute);
        PointerPressed += (_, _) => Skip();
        KeyDown += (_, e) => { e.Handled = true; Skip(); };
    }

    /// <summary>Starts it; the sound too unless <paramref name="sound"/> is false.</summary>
    public void Run(bool sound)
    {
        IsVisible = true;
        _done = false;
        if (sound) BootSound.Play(Services.StreamLauncher.Trace);
        _clock = System.Diagnostics.Stopwatch.StartNew();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000 / 60.0), DispatcherPriority.Render, (_, _) => Frame(_clock.Elapsed.TotalSeconds));
        _timer.Start();
        Frame(0);
        Focus();
    }

    /// <summary>Jumps to the fade-out (a key, click or controller button).</summary>
    public void Skip()
    {
        if (_done || _clock is null) return;
        double t = _clock.Elapsed.TotalSeconds;
        if (t < FadeFrom) _skipShift = FadeFrom - t;
    }
    private double _skipShift;

    /// <summary>Where it is at <paramref name="t"/> seconds (public for screenshots).</summary>
    public void Frame(double t)
    {
        t += _skipShift;
        if (t >= Total) { Finish(); return; }

        // The tile: springs from 60% to full size as it fades in, landing with the sound's low note.
        double tile = Progress(t, 0.0, BootSound.Land + 0.12);
        Tile.Opacity = Progress(t, 0, 0.22);
        Tile.RenderTransform = new ScaleTransform(Lerp(0.6, 1, BackOut(tile)), Lerp(0.6, 1, BackOut(tile)));
        Glow.Opacity = Progress(t, BootSound.Land - 0.1, BootSound.Land + 0.25) * (1 - 0.5 * Progress(t, 1.0, FadeFrom));

        double play = Progress(t, BootSound.Land - 0.02, BootSound.Land + 0.2);
        Play.Opacity = Progress(t, BootSound.Land - 0.02, BootSound.Land + 0.08);
        Play.RenderTransform = new ScaleTransform(Lerp(0.3, 1, BackOut(play)), Lerp(0.3, 1, BackOut(play)));

        Wave(Wave1, t, BootSound.Wave1, 1);
        Wave(Wave2, t, BootSound.Wave2, 0.55); // the outer wave is fainter, like the icon

        Sheen.Opacity = t > 0.95 && t < 1.6 ? 1 : 0;
        Sheen.RenderTransform = new TransformGroup { Children = { new RotateTransform(20), new TranslateTransform(Lerp(-120, 300, EaseInOut(Progress(t, 0.95, 1.55))), 0) } };

        double word = Progress(t, 0.9, 1.3);
        Word.Opacity = word;
        Word.RenderTransform = new TranslateTransform(0, Lerp(14, 0, EaseOut(word)));

        // The whole thing fades as the logo grows a touch.
        double fade = Progress(t, FadeFrom, Total);
        Opacity = 1 - EaseIn(fade);
        double grow = 1 + 0.06 * EaseIn(fade);
        Logo.RenderTransform = new ScaleTransform(grow, grow);
    }

    private static void Wave(Avalonia.Controls.Shapes.Path wave, double t, double at, double opacity)
    {
        double p = Progress(t, at - 0.04, at + 0.18);
        wave.Opacity = opacity * Progress(t, at - 0.04, at + 0.06);
        double s = Lerp(0.82, 1, BackOut(p));
        wave.RenderTransform = new ScaleTransform(s, s);
    }

    private void Finish()
    {
        if (_done) return;
        _done = true;
        _timer?.Stop();
        IsVisible = false;
        Finished?.Invoke();
    }

    private static double Progress(double t, double from, double to) => Math.Clamp((t - from) / (to - from), 0, 1);
    private static double Lerp(double a, double b, double p) => a + (b - a) * p;
    private static double EaseOut(double p) => 1 - Math.Pow(1 - p, 3);
    private static double EaseIn(double p) => p * p * p;
    private static double EaseInOut(double p) => p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;
    private static double BackOut(double p) { const double c = 1.70158; return 1 + (c + 1) * Math.Pow(p - 1, 3) + c * Math.Pow(p - 1, 2); }
}
