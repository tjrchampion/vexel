using SkiaSharp;
using XStream.Core.Live;

namespace XStream.Player;

/// <summary>
/// Go live in the stream menu: a "Go live" / "Stop live" item on the Stream tab with the broadcast's status as its
/// value (Connecting…, Live 0:12:34 · 5.8 Mbps, Reconnecting…, or what went wrong), and a small LIVE pill in the
/// top-right corner while it's on.
/// </summary>
public sealed partial class StreamOverlay
{
    private LiveStatus? _live;

    /// <summary>"Go live" or "Stop live" chosen in the menu.</summary>
    public event Action? GoLiveToggled;

    /// <summary>The broadcast's status (null: not live). Any thread; redraws only when the shown text changes.</summary>
    public void SetLive(LiveStatus? status)
    {
        lock (_gate)
        {
            string before = LiveText(_live), after = LiveText(status);
            bool pill = LiveShownLocked;
            _live = status;
            if (before != after || pill != LiveShownLocked) _dirty = true;
        }
    }

    /// <summary>Menu text for the item (for tests).</summary>
    public string LiveMenuText { get { lock (_gate) return $"{LiveLabelLocked()}: {LiveValueLocked()}"; } }

    private bool LiveShownLocked => _live is { State: LiveState.Live or LiveState.Connecting or LiveState.Reconnecting };
    private bool LiveShown { get { lock (_gate) return !_mini && LiveShownLocked; } }

    private string LiveLabel() { lock (_gate) return LiveLabelLocked(); }
    private string LiveLabelLocked() => LiveShownLocked ? "Stop live" : "Go live";
    private string LiveValue() { lock (_gate) return LiveValueLocked(); }
    private string LiveValueLocked() => _live is null || _live.State == LiveState.Off ? "Off" : LiveText(_live);

    /// <summary>A plain one-line status: "Live 12:34 · 5.8 Mbps".</summary>
    public static string LiveText(LiveStatus? s) => s?.State switch
    {
        LiveState.Connecting => "Connecting…",
        LiveState.Live => $"Live {Clock(s.Elapsed)}{(s.Mbps > 0 ? $" · {s.Mbps:F1} Mbps" : "")}{(s.NoSound ? " · no sound" : "")}",
        LiveState.Reconnecting => "Reconnecting…",
        LiveState.Failed => s.Problem ?? "Couldn't go live",
        _ => "Off",
    };

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t:m\\:ss}";

    /// <summary>Top-right pill: red LIVE and the time while live, amber while connecting or reconnecting.</summary>
    private void DrawLive(SKCanvas c)
    {
        LiveStatus? s;
        lock (_gate) { if (!LiveShownLocked) return; s = _live; }
        bool on = s!.State == LiveState.Live;
        string text = on ? $"LIVE  {Clock(s.Elapsed)}" : s.State == LiveState.Reconnecting ? "LIVE · reconnecting" : "Going live…";
        using var f = Font(Bold, 24, Text);
        float h = 56, w = 56 + f.MeasureText(text) + 24, x = CanvasWidth - w - 48, y = 40;
        using (var bg = Fill(new SKColor(0x0C, 0x0E, 0x12, 0xD0))) c.DrawRoundRect(x, y, w, h, h / 2, h / 2, bg);
        using (var dot = Fill(on ? new SKColor(0xFF, 0x3B, 0x3B) : Warn)) c.DrawCircle(x + 28, y + h / 2, 8, dot);
        c.DrawText(text, x + 50, y + h / 2 + 9, f);
    }
}
