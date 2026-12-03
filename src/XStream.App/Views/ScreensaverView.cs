using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using XStream.App.Controls;

namespace XStream.App.Views;

/// <summary>
/// After a while with nothing pressed: your games' art drifting by, or one of the moving backgrounds, and the time, which
/// wanders so nothing's left burnt into an OLED screen. Fades in; the first touch of anything fades it out and does nothing else.
/// </summary>
public sealed class ScreensaverView : Panel
{
    private static readonly TimeSpan Each = TimeSpan.FromSeconds(16);
    private const double Cross = 2.5; // seconds
    private readonly AnimatedBackdrop _moving = new() { Paused = true };
    private readonly Pictures _pictures = new();
    private readonly TextBlock _clock = new() { FontWeight = FontWeight.Light, Foreground = Brushes.White, Opacity = 0.85, IsHitTestVisible = false };
    private readonly DispatcherTimer _tick = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<string> _art = [];
    private int _next, _version, _seconds;

    public ScreensaverView()
    {
        IsVisible = false;
        Opacity = 0;
        Background = Brushes.Black;
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.None);
        Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(900) }];
        _clock.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        _clock.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;
        Children.Add(_moving);
        Children.Add(_pictures);
        Children.Add(_clock);
        _tick.Tick += (_, _) => Second();
    }

    public bool On { get; private set; }

    /// <param name="kind">"art", or a moving background's name.</param>
    /// <param name="art">Pictures on disk (none: a moving background instead).</param>
    public void Start(string kind, IReadOnlyList<string> art)
    {
        if (On) return;
        On = true;
        _version++;
        _art = kind == "art" ? art.OrderBy(_ => Random.Shared.Next()).ToList() : [];
        bool pictures = _art.Count > 0;
        _pictures.IsVisible = pictures;
        _moving.IsVisible = !pictures;
        if (!pictures) _moving.Kind = kind == "art" ? "aurora" : kind;
        _moving.Paused = pictures;
        _moving.Opacity = 0.75;
        (_next, _seconds) = (0, 0);
        IsVisible = true;
        Second();
        _tick.Start();
        Dispatcher.UIThread.Post(() => { if (On) Opacity = 1; }, DispatcherPriority.Loaded);
        if (pictures) _ = ShowNextAsync(_version);
    }

    public void Stop()
    {
        if (!On) return;
        On = false;
        int v = ++_version;
        _tick.Stop();
        Opacity = 0;
        DispatcherTimer.RunOnce(() => { if (v != _version) return; IsVisible = false; _moving.Paused = true; _pictures.Clear(); }, TimeSpan.FromSeconds(1));
    }

    private void Second()
    {
        _clock.FontSize = Math.Max(40, Bounds.Height * 0.11);
        _clock.Text = DateTime.Now.ToString("t", CultureInfo.CurrentCulture);
        // A slow figure of eight, well inside the edges.
        double t = _seconds++ / 47.0, w = Math.Max(0, Bounds.Width - _clock.Bounds.Width), h = Math.Max(0, Bounds.Height - _clock.Bounds.Height);
        _clock.Margin = new Thickness(w * (0.5 + 0.4 * Math.Sin(t)), h * (0.5 + 0.38 * Math.Sin(t * 2 + 1)), 0, 0);
        if (_art.Count > 1 && _seconds > 1 && _seconds % (int)Each.TotalSeconds == 0) _ = ShowNextAsync(_version);
    }

    private async Task ShowNextAsync(int v)
    {
        // A missing or broken picture is passed over, but not for ever.
        for (int tries = 0; tries < Math.Min(6, _art.Count); tries++)
        {
            string path = _art[_next++ % _art.Count];
            try
            {
                var bmp = await Task.Run(() => { using var f = File.OpenRead(path); return Bitmap.DecodeToWidth(f, 1920); });
                if (v != _version) { bmp.Dispose(); return; }
                _pictures.Show(bmp);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        if (v == _version && !_pictures.Any) { _pictures.IsVisible = false; _moving.IsVisible = true; _moving.Paused = false; }
    }

    /// <summary>One picture moving slowly over the screen, fading into the next.</summary>
    private sealed class Pictures : Control
    {
        private readonly System.Diagnostics.Stopwatch _time = System.Diagnostics.Stopwatch.StartNew();
        private (Bitmap Image, double At, int Way)? _now, _before;
        private int _count;
        private bool _looping;
        private TimeSpan _last;
        public bool Any => _now is not null;

        public Pictures() { IsHitTestVisible = false; ClipToBounds = true; }

        public void Show(Bitmap b)
        {
            _before?.Image.Dispose();
            _before = _now;
            _now = (b, _time.Elapsed.TotalSeconds, _count++);
            if (_looping || TopLevel.GetTopLevel(this) is not { } top) return;
            _looping = true;
            top.RequestAnimationFrame(Frame);
        }

        public void Clear()
        {
            _before?.Image.Dispose(); _now?.Image.Dispose();
            _before = _now = null;
            InvalidateVisual();
        }

        private void Frame(TimeSpan now)
        {
            if (_now is null || TopLevel.GetTopLevel(this) is not { } top) { _looping = false; return; }
            if (now - _last >= TimeSpan.FromMilliseconds(32)) { _last = now; InvalidateVisual(); } // about 30 a second
            top.RequestAnimationFrame(Frame);
        }

        public override void Render(DrawingContext ctx)
        {
            double t = _time.Elapsed.TotalSeconds;
            if (_now is not { } n) return;
            double fade = Math.Clamp((t - n.At) / Cross, 0, 1);
            if (_before is { } b && fade < 1) Draw(ctx, b.Image, t - b.At, b.Way, 1);
            Draw(ctx, n.Image, t - n.At, n.Way, fade);
            ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0)), new Rect(Bounds.Size)); // easy on the eyes in the dark
        }

        private void Draw(DrawingContext ctx, Bitmap image, double t, int way, double opacity)
        {
            if (Bounds.Width < 1 || Bounds.Height < 1 || image.Size.Width < 1) return;
            double p = Math.Clamp(t / (Each.TotalSeconds + Cross + 1), 0, 1);
            double zoom = way % 2 == 0 ? 1.06 + 0.1 * p : 1.16 - 0.1 * p;
            double k = Math.Max(Bounds.Width / image.Size.Width, Bounds.Height / image.Size.Height) * zoom;
            double w = image.Size.Width * k, h = image.Size.Height * k;
            double x = (way / 2 % 2 == 0 ? p : 1 - p), y = 0.5 + (way % 3 - 1) * 0.35 * (p - 0.5);
            using (ctx.PushOpacity(opacity))
            using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
                ctx.DrawImage(image, new Rect((Bounds.Width - w) * x, (Bounds.Height - h) * y, w, h));
        }
    }
}
