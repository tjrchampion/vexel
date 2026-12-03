using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using XStream.App.Services;
using XStream.Core.Handheld;

namespace XStream.App.Views;

public sealed class StatLine(string name, string value)
{
    public string Name { get; } = name;
    public string Value { get; } = value;
}

/// <summary>
/// The performance display: a strip in the top left corner over a game on this computer, always on top, that clicks go
/// through and that never takes the front (as <see cref="ToastWindow"/>). Only up while the game's in front.
/// </summary>
public partial class StatsWindow : Window
{
    public StatsWindow() => InitializeComponent();

    public void Show(Window main, IReadOnlyList<(string Name, string Value)> lines)
    {
        Items.ItemsSource = lines.Select(l => new StatLine(l.Name, l.Value)).ToList();
        if ((Screens.ScreenFromWindow(main) ?? Screens.Primary) is { } s)
            Position = new PixelPoint(s.Bounds.X + (int)(14 * s.Scaling), s.Bounds.Y + (int)(14 * s.Scaling));
        if (IsVisible) return;
        Show();
        WindowFront.MakeOverlay(this, noActivate: true, clickThrough: true);
        WindowFront.ShowWithoutActivating(this);
    }

    /// <summary>Once a second while a game's in front and its stats are on: reads, and shows.</summary>
    public static void Run(Window main, PowerService power, Func<bool> quickOpen)
    {
        if (!OverlayWindow.Supported || !PerfStats.Supported) return;
        StatsWindow? window = null;
        PerfStats? stats = null;
        bool busy = false;
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, async (_, _) =>
        {
            if (busy) return;
            string how = power.Stats;
            if (how == "off" || power.Active?.Local is not { } game || main.IsActive || quickOpen()) { window?.Hide(); return; }
            busy = true;
            try
            {
                stats ??= await Task.Run(() => new PerfStats(AmdGraphics.Open(StreamLauncher.Trace)));
                int? fps = stats.NeedsFrameEvents && game.ProcessId is { } pid ? await ElevatedHelper.FramesAsync(pid) : null;
                var sample = await Task.Run(() => stats.Read(fps));
                var lines = PerfStats.Lines(sample, how == "full");
                if (lines.Count == 0 || main.IsActive) { window?.Hide(); return; }
                (window ??= new StatsWindow()).Show(main, lines);
            }
            catch (Exception e) { StreamLauncher.Trace("Game stats: " + e.Message); }
            finally { busy = false; }
        });
        timer.Start();
    }
}
