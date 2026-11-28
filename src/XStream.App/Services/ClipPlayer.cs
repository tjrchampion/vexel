using System.Diagnostics;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using XStream.Core.Video;

namespace XStream.App.Services;

/// <summary>
/// Plays a saved clip inside the launcher (the Clips page's viewer): decodes on its own thread with the stream's
/// decoders (<see cref="ClipPreview"/>) and hands pictures to the UI as bitmaps. No sound: "Open" plays it with
/// sound in the system's player. Shown at up to 1280 pixels wide (larger clips are shrunk as they're converted).
/// </summary>
public sealed class ClipPlayer : IDisposable
{
    private readonly ClipPreview _preview;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _shown = new(true);
    private readonly object _gate = new();
    private readonly WriteableBitmap[] _bitmaps = new WriteableBitmap[3];
    private readonly int _step;
    private int _bitmap;
    private double? _seekTo;
    private bool _play, _stop;
    private double _until;

    /// <summary>A new picture to show, and its time (ms). On the UI thread.</summary>
    public event Action<Bitmap, double>? FrameShown;
    /// <summary>Playing started or stopped (reached the end, or paused). On the UI thread.</summary>
    public event Action<bool>? PlayingChanged;

    public IReadOnlyList<Mp4Sample> Frames => _preview.Clip.Video;
    public double DurationMs => _preview.Clip.DurationMs;
    public bool IsPlaying { get { lock (_gate) return _play; } }
    /// <summary>Time of the picture showing now (ms).</summary>
    public double PositionMs { get; private set; }

    private ClipPlayer(ClipPreview preview)
    {
        _preview = preview;
        int w = Math.Max(16, preview.Clip.Width), h = Math.Max(16, preview.Clip.Height);
        _step = w > 1280 ? (int)Math.Ceiling(w / 1280.0) : 1;
        for (int i = 0; i < _bitmaps.Length; i++)
            _bitmaps[i] = new WriteableBitmap(new PixelSize(w / _step, h / _step), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        _thread = new Thread(Run) { IsBackground = true, Name = "xstream-clip-player" };
        _thread.Start();
    }

    /// <summary>Opens a clip (throws if it can't be read or there's no decoder) and shows its first picture.</summary>
    public static ClipPlayer Open(string path)
    {
        var p = new ClipPlayer(ClipPreview.Open(path));
        p.Seek(0);
        return p;
    }

    /// <summary>Show the picture at <paramref name="ms"/> (stops playing). Only the latest request counts.</summary>
    public void Seek(double ms)
    {
        lock (_gate) { _seekTo = ms; _play = false; }
        _wake.Set();
    }

    /// <summary>Play from <paramref name="fromMs"/> to <paramref name="untilMs"/>.</summary>
    public void Play(double fromMs, double untilMs)
    {
        lock (_gate) { _seekTo = fromMs; _play = true; _until = untilMs; }
        _wake.Set();
    }

    public void Pause()
    {
        lock (_gate) _play = false;
        _wake.Set();
    }

    private void Run()
    {
        bool wasPlaying = false;
        int next = 0;
        var clock = new Stopwatch();
        double clockFrom = 0;
        while (true)
        {
            double? seek; bool play; double until;
            lock (_gate) { if (_stop) return; seek = _seekTo; _seekTo = null; play = _play; until = _until; }
            if (play != wasPlaying) { wasPlaying = play; Post(() => PlayingChanged?.Invoke(play)); }
            try
            {
                if (seek is { } at)
                {
                    int i = _preview.IndexAt(at);
                    using (var pic = _preview.Frame(i)) Show(pic, Frames[i].AtMs);
                    next = i + 1;
                    clockFrom = Frames[i].AtMs;
                    clock.Restart();
                    continue;
                }
                if (!play) { _wake.WaitOne(); continue; }
                if (next >= Frames.Count || Frames[next].AtMs >= until)
                {
                    lock (_gate) if (_seekTo is null) _play = false;
                    continue;
                }
                // Wait for the frame's moment (a seek or pause wakes us early).
                double due = Frames[next].AtMs - clockFrom - clock.Elapsed.TotalMilliseconds;
                if (due > 1 && _wake.WaitOne(TimeSpan.FromMilliseconds(due))) continue;
                using (var pic = _preview.Frame(next))
                    // Running late (a slow decoder): keep decoding, skip showing until caught up.
                    if (Frames[next].AtMs - clockFrom - clock.Elapsed.TotalMilliseconds > -100 || next + 1 >= Frames.Count) Show(pic, Frames[next].AtMs);
                next++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
            {
                lock (_gate) _play = false;
            }
        }
    }

    private void Show(DecodedPicture? pic, double atMs)
    {
        if (pic is null) return;
        _shown.Wait(); // the UI has taken the last picture: the next bitmap isn't on screen
        var bmp = _bitmaps[_bitmap = (_bitmap + 1) % _bitmaps.Length];
        using (var fb = bmp.Lock())
        {
            if (pic.Width / _step > fb.Size.Width || pic.Height / _step > fb.Size.Height) return; // size changed mid-clip: not shown
            if (!PictureToRgb.Convert(pic, _preview.Format, _step, fb.Address, fb.RowBytes, bgra: true)) return;
        }
        _shown.Reset();
        PositionMs = atMs;
        Post(() => { _shown.Set(); FrameShown?.Invoke(bmp, atMs); });
    }

    private static void Post(Action a) => Dispatcher.UIThread.Post(a);

    public void Dispose()
    {
        lock (_gate) _stop = true;
        _wake.Set();
        _shown.Set();
        Task.Run(() =>
        {
            _thread.Join(2000);
            _preview.Dispose();
        });
    }
}
