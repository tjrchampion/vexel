using System.Globalization;
using SkiaSharp;
using XStream.Core.Xbox;

namespace XStream.Player;

/// <summary>Where the Achievements panel's list has got to.</summary>
public enum AchievementsState { Loading, Ready, NoGame, Failed }

/// <summary>What the stream menu's Achievements panel shows: the game running now and its whole list.</summary>
public sealed record AchievementsPanel(AchievementsState State, string? TitleId = null, string? Game = null, IReadOnlyList<Achievement>? List = null)
{
    public IReadOnlyList<Achievement> Items => List ?? [];
}

/// <summary>Gamerscore and how much of the game is done.</summary>
/// <param name="Percent">Share of the achievements unlocked, rounded down (100 only when every one is).</param>
public sealed record AchievementSummary(int Earned, int Total, int Unlocked, int Count, int Percent);

/// <summary>
/// The panel's sums and order, kept apart from the drawing so they can be tested: closest to unlocking first
/// (achievements with progress, furthest along first), then the other locked ones (smallest gamerscore first), then
/// the unlocked ones (newest first). Secret achievements keep their description hidden until they're unlocked.
/// </summary>
public static class AchievementList
{
    public const string SecretText = "Secret achievement";

    /// <summary>How far along it is, 0 to 1 (unlocked: 1; locked without a counted target: 0).</summary>
    public static double Fraction(Achievement a) =>
        a.Unlocked ? 1 : a.ProgressTarget is > 0 and var t && a.ProgressCurrent is { } c ? Math.Clamp(c / (double)t, 0, 1) : 0;

    /// <summary>Locked, with some progress toward its target (34 of 50).</summary>
    public static bool InProgress(Achievement a) => !a.Unlocked && a.ProgressTarget is > 0 && a.ProgressCurrent is > 0;

    public static IReadOnlyList<Achievement> Sort(IEnumerable<Achievement> list) =>
        list.OrderBy(a => InProgress(a) ? 0 : a.Unlocked ? 2 : 1)
            .ThenByDescending(a => InProgress(a) ? Fraction(a) : 0)
            .ThenByDescending(a => a.Unlocked ? a.UnlockedAt ?? DateTimeOffset.MinValue : DateTimeOffset.MinValue)
            .ThenBy(a => a.Unlocked ? 0 : a.Gamerscore)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    public static AchievementSummary Summary(IReadOnlyCollection<Achievement> list)
    {
        int unlocked = list.Count(a => a.Unlocked);
        return new AchievementSummary(list.Where(a => a.Unlocked).Sum(a => a.Gamerscore), list.Sum(a => a.Gamerscore), unlocked, list.Count,
            list.Count == 0 ? 0 : (int)Math.Floor(unlocked * 100.0 / list.Count));
    }

    /// <summary>The line under the name: what to do (locked), what was done (unlocked), or "Secret achievement".</summary>
    public static string Description(Achievement a) =>
        a.Unlocked ? (a.Description.Length > 0 ? a.Description : a.LockedDescription)
        : a.IsSecret ? SecretText
        : a.LockedDescription.Length > 0 ? a.LockedDescription : a.Description;

    /// <summary>"34 / 50" for one with progress, else null.</summary>
    public static string? Progress(Achievement a) =>
        !a.Unlocked && a.ProgressTarget is > 0 and var t ? $"{a.ProgressCurrent ?? 0} / {t}" : null;

    /// <summary>"Unlocked today", "Unlocked 3 Nov 2023", "34 / 50" or "Locked".</summary>
    public static string Status(Achievement a, DateTime today)
    {
        if (a.Unlocked)
        {
            if (a.UnlockedAt is not { } at) return "Unlocked";
            var local = at.ToLocalTime().Date;
            return local == today.Date ? "Unlocked today" : local == today.Date.AddDays(-1) ? "Unlocked yesterday"
                : "Unlocked " + local.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        }
        return Progress(a) ?? "Locked";
    }

    /// <summary>The one closest to unlocking (the most progress toward its target), or null when none has any.</summary>
    public static Achievement? NextUp(IEnumerable<Achievement> list) =>
        list.Where(InProgress).OrderByDescending(Fraction).ThenBy(a => a.Gamerscore).FirstOrDefault();

    /// <summary>"Next: Name · 34/50" (a long name is cut short).</summary>
    public static string NextText(Achievement a)
    {
        string name = a.Name.Length > 32 ? a.Name[..31].TrimEnd() + "…" : a.Name;
        return $"Next: {name} · {a.ProgressCurrent ?? 0}/{a.ProgressTarget}";
    }
}

/// <summary>
/// Achievements in the stream menu: "Achievements" on the Game tab opens a panel with the running game's gamerscore,
/// how much is done and every achievement (icon, name, description, gamerscore, and when it unlocked or how far along
/// it is). Up / down scroll (up from the top reaches the Unlocked switch), LB / RB jump a page, B goes back to the menu.
/// The session loads the list when the panel opens (and again after an unlock); nothing here waits on the network.
/// </summary>
public sealed partial class StreamOverlay
{
    private const int AchRowsShown = 6;

    private bool _achOpen;
    private int _aSel;      // -1: the Unlocked switch; 0 and up: a row
    private int _aScroll;   // the first row on screen
    private bool _aShowUnlocked = true;
    private AchievementsPanel? _aPanel;
    private IReadOnlyList<Achievement> _aRows = [];
    private readonly List<(SKRect rect, int row)> _aHits = [];
    private SKRect _aPanelRect;
    private readonly Dictionary<string, SKImage?> _aIcons = [];
    private readonly HashSet<string> _aIconsLoading = [];

    /// <summary>"Achievements" chosen: the session loads (or refreshes) the running game's list.</summary>
    public event Action? AchievementsOpened;

    /// <summary>Fetches an icon's bytes (any thread; null or an exception: no icon). Unset: plain tiles instead.</summary>
    public Func<string, Task<byte[]?>>? LoadIcon { get; set; }

    /// <summary>The panel's contents (any thread). A different game's list starts back at the top.</summary>
    public void SetAchievements(AchievementsPanel? panel)
    {
        lock (_gate)
        {
            if (panel?.TitleId != _aPanel?.TitleId) { _aSel = 0; _aScroll = 0; }
            _aPanel = panel;
            RebuildAchievementRows();
        }
    }

    /// <summary>The game's list as last set (the session checks it before loading again).</summary>
    public AchievementsPanel? Achievements { get { lock (_gate) return _aPanel; } }

    /// <summary>Open the menu straight on the Achievements panel (testing and screenshots).</summary>
    public void OpenAchievementsPanel()
    {
        lock (_gate) { _menu = true; _barUntilMs = 0; ResetMenu(); }
        OpenAchievements();
    }

    public bool AchievementsOpen { get { lock (_gate) return _achOpen; } }
    /// <summary>The selected row's name, or "Show unlocked" / "Hide unlocked" on the switch (tests).</summary>
    public string? AchievementSelection
    {
        get
        {
            lock (_gate)
                return _aSel < 0 ? (_aShowUnlocked ? "Hide unlocked" : "Show unlocked") : _aSel < _aRows.Count ? _aRows[_aSel].Name : null;
        }
    }
    /// <summary>The rows in order, as the panel lists them (tests).</summary>
    public IReadOnlyList<string> AchievementRows { get { lock (_gate) return _aRows.Select(a => a.Name).ToArray(); } }
    /// <summary>The first row on screen (tests).</summary>
    public int AchievementScroll { get { lock (_gate) return _aScroll; } }
    /// <summary>"Next: Name · 34/50" once the list is in (the menu's Achievements row shows it).</summary>
    public string? NextAchievement
    {
        get
        {
            lock (_gate)
                return _aPanel is { State: AchievementsState.Ready } p && AchievementList.NextUp(p.Items) is { } n ? AchievementList.NextText(n) : null;
        }
    }

    // Call holding _gate.
    private void RebuildAchievementRows()
    {
        var all = _aPanel?.Items ?? [];
        _aRows = AchievementList.Sort(_aShowUnlocked ? all : all.Where(a => !a.Unlocked));
        _aSel = Math.Clamp(_aSel, -1, Math.Max(-1, _aRows.Count - 1));
        _aScroll = Math.Clamp(_aScroll, 0, Math.Max(0, _aRows.Count - AchRowsShown));
        _dirty = true;
    }

    private void OpenAchievements()
    {
        lock (_gate)
        {
            _achOpen = true; _aSel = _aRows.Count > 0 ? 0 : -1; _aScroll = 0;
            _aPanel ??= new AchievementsPanel(AchievementsState.Loading);
            _dirty = true;
        }
        AchievementsOpened?.Invoke();
    }

    /// <summary>The menu row's value: the next one up, else the gamerscore, else nothing (a "›" instead).</summary>
    private string? AchievementsValue()
    {
        lock (_gate)
        {
            if (_aPanel is not { State: AchievementsState.Ready } p || p.Items.Count == 0) return null;
            if (AchievementList.NextUp(p.Items) is { } next) return AchievementList.NextText(next);
            var s = AchievementList.Summary(p.Items);
            return $"{s.Earned.ToString("N0", CultureInfo.InvariantCulture)} / {s.Total.ToString("N0", CultureInfo.InvariantCulture)}G";
        }
    }

    /// <summary>B in the panel: back to the menu. False when the panel isn't open.</summary>
    private bool AchievementsBack()
    {
        lock (_gate)
        {
            if (!_achOpen) return false;
            _achOpen = false; _dirty = true;
            return true;
        }
    }

    /// <summary>Up / down a row (stops at both ends; up from the first row reaches the Unlocked switch).</summary>
    private bool AchievementsMove(int d)
    {
        lock (_gate)
        {
            if (!_achOpen) return false;
            _aSel = Math.Clamp(_aSel + d, -1, Math.Max(-1, _aRows.Count - 1));
            KeepAchievementInView();
            return true;
        }
    }

    /// <summary>LB / RB (Tab, Q / E): a page up or down.</summary>
    private bool AchievementsPage(int d)
    {
        lock (_gate)
        {
            if (!_achOpen) return false;
            if (_aRows.Count == 0) return true;
            _aSel = Math.Clamp(Math.Max(0, _aSel) + d * AchRowsShown, 0, _aRows.Count - 1);
            _aScroll = Math.Clamp(_aScroll + d * AchRowsShown, 0, Math.Max(0, _aRows.Count - AchRowsShown));
            KeepAchievementInView();
            return true;
        }
    }

    // Call holding _gate.
    private void KeepAchievementInView()
    {
        int sel = Math.Max(0, _aSel);
        if (sel < _aScroll) _aScroll = sel;
        if (sel >= _aScroll + AchRowsShown) _aScroll = sel - AchRowsShown + 1;
        _aScroll = Math.Clamp(_aScroll, 0, Math.Max(0, _aRows.Count - AchRowsShown));
        _dirty = true;
    }

    /// <summary>A on the Unlocked switch shows or hides the unlocked ones; left / right and A on a row do nothing.</summary>
    private bool AchievementsChange(int dir, bool activate)
    {
        lock (_gate)
        {
            if (!_achOpen) return false;
            if (activate && _aSel < 0) ToggleUnlocked();
            return true;
        }
    }

    // Call holding _gate.
    private void ToggleUnlocked()
    {
        _aShowUnlocked = !_aShowUnlocked;
        _aScroll = 0;
        RebuildAchievementRows();
    }

    /// <summary>Taps while the panel is open. True when handled here.</summary>
    private bool AchievementsClick(int x, int y)
    {
        lock (_gate)
        {
            if (!_menu || !_achOpen) return false;
            foreach (var (r, row) in _aHits)
                if (r.Contains(x, y))
                {
                    _aSel = row;
                    if (row < 0) ToggleUnlocked();
                    _dirty = true;
                    return true;
                }
            if (!_aPanelRect.Contains(x, y)) { _menu = false; _dirty = true; } // tap outside closes
            return true;
        }
    }

    // ---- Drawing ---------------------------------------------------------------------------------------

    /// <summary>The icon if it's loaded; otherwise starts loading it (off this thread) and returns null for now.</summary>
    private SKImage? AchievementIcon(string? url)
    {
        if (url is null) return null;
        Func<string, Task<byte[]?>>? load;
        lock (_gate)
        {
            if (_aIcons.TryGetValue(url, out var img)) return img;
            load = LoadIcon;
            if (load is null || !_aIconsLoading.Add(url)) return null;
        }
        _ = Task.Run(async () =>
        {
            SKImage? img = null;
            try { if (await load(url) is { Length: > 0 } bytes) img = SKImage.FromEncodedData(bytes); }
            catch { /* no icon: a plain tile */ }
            lock (_gate) { _aIcons[url] = img; _aIconsLoading.Remove(url); _dirty = true; }
        });
        return null;
    }

    // Locked achievements' icons in grey, a little faded.
    private static readonly float[] Grey =
    [
        0.30f, 0.59f, 0.11f, 0, 0,
        0.30f, 0.59f, 0.11f, 0, 0,
        0.30f, 0.59f, 0.11f, 0, 0,
        0, 0, 0, 0.55f, 0,
    ];

    private void DrawAchievements(SKCanvas c)
    {
        AchievementsPanel p;
        IReadOnlyList<Achievement> rows;
        int sel, scroll;
        bool showUnlocked;
        lock (_gate) { p = _aPanel ?? new AchievementsPanel(AchievementsState.Loading); rows = _aRows; sel = _aSel; scroll = _aScroll; showUnlocked = _aShowUnlocked; }
        var hits = new List<(SKRect, int)>();

        using (var dim = Fill(new SKColor(0, 0, 0, 0x8C))) c.DrawRect(0, 0, CanvasWidth, CanvasHeight, dim);
        float pw = 1560, ph = 960, px = (CanvasWidth - pw) / 2, py = (CanvasHeight - ph) / 2;
        var panel = new SKRect(px, py, px + pw, py + ph);
        using (var bg = Fill(Panel)) c.DrawRoundRect(panel, 32, 32, bg);
        using (var border = new SKPaint { Color = new SKColor(0x3D, 0xDC, 0x97, 0x50), IsStroke = true, StrokeWidth = 2, IsAntialias = true })
            c.DrawRoundRect(panel, 32, 32, border);

        // Header: the game, its gamerscore, how much is done.
        float lx = px + 64, w = pw - 128, y = py + 76, right = lx + w;
        var sum = AchievementList.Summary(p.Items);
        bool ready = p.State == AchievementsState.Ready && p.Items.Count > 0;
        using (var label = Font(Bold, 20, Accent)) c.DrawText("ACHIEVEMENTS", lx, y, label);
        using (var title = Font(Bold, 46, Text)) c.DrawText(Trim(p.Game ?? "This game", title, w - 560), lx, y + 58, title);
        if (ready)
        {
            using var big = Font(Bold, 46, Text);
            using var of = Font(Bold, 28, Muted);
            string total = $" / {sum.Total.ToString("N0", CultureInfo.InvariantCulture)}G", earned = sum.Earned.ToString("N0", CultureInfo.InvariantCulture);
            float tx = right - of.MeasureText(total);
            c.DrawText(total, tx, y + 58, of);
            c.DrawText(earned, tx - big.MeasureText(earned), y + 58, big);
            using var sub = Font(Regular, 22, Muted);
            string done = $"{sum.Unlocked} of {sum.Count} unlocked · {sum.Percent}% complete";
            c.DrawText(done, right - sub.MeasureText(done), y + 100, sub);
            if (AchievementList.NextUp(p.Items) is { } next)
                using (var hint = Font(Regular, 22, Accent)) c.DrawText(Trim(AchievementList.NextText(next), hint, w - sub.MeasureText(done) - 48), lx, y + 100, hint);
            // The bar: share of the achievements unlocked.
            var bar = new SKRect(lx, y + 124, right, y + 136);
            using (var track = Fill(Tile)) c.DrawRoundRect(bar, 6, 6, track);
            if (sum.Percent > 0 || sum.Unlocked > 0)
                using (var fill = Fill(Accent)) c.DrawRoundRect(new SKRect(bar.Left, bar.Top, bar.Left + Math.Max(12, bar.Width * sum.Unlocked / sum.Count), bar.Bottom), 6, 6, fill);
        }

        // The Unlocked switch, and how many are listed.
        float fy = y + 158;
        var chip = new SKRect(right - 300, fy, right, fy + 50);
        DrawButton(c, chip, showUnlocked ? "Hide unlocked" : "Show unlocked", sel < 0, danger: false);
        hits.Add((chip, -1));
        if (ready)
            using (var sec = Font(Bold, 17, Faint))
                c.DrawText(showUnlocked ? $"{rows.Count} ACHIEVEMENTS · CLOSEST TO UNLOCKING FIRST" : $"{rows.Count} STILL TO UNLOCK · CLOSEST FIRST", lx, chip.MidY + 6, sec);

        // The list.
        float top = chip.Bottom + 18, rh = 86, gap = 4;
        var listRect = new SKRect(lx, top, right, top + AchRowsShown * (rh + gap));
        string? message = p.State switch
        {
            AchievementsState.Loading => "Loading achievements…",
            AchievementsState.NoGame => "No game running. Start one to see its achievements.",
            AchievementsState.Failed => "Couldn't load achievements. Some games and apps don't have any.",
            _ when p.Items.Count == 0 => "This game has no achievements.",
            _ when rows.Count == 0 => "All unlocked. Nicely done.",
            _ => null,
        };
        if (message is not null)
            using (var m = Font(Bold, 28, Muted)) c.DrawText(message, listRect.MidX - m.MeasureText(message) / 2, listRect.Top + 160, m);
        using var nameF = Font(Bold, 27, Text);
        using var descF = Font(Regular, 21, Muted);
        using var scoreF = Font(Bold, 27, Text);
        using var statF = Font(Regular, 20, Muted);
        using var sep = Fill(new SKColor(0x22, 0x27, 0x2F));
        bool scrolls = rows.Count > AchRowsShown;
        float rowRight = scrolls ? right - 24 : right;
        var today = DateTime.Now;
        for (int i = scroll; i < Math.Min(rows.Count, scroll + AchRowsShown); i++)
        {
            var a = rows[i];
            float ry = top + (i - scroll) * (rh + gap);
            var r = new SKRect(lx, ry, rowRight, ry + rh);
            hits.Add((r, i));
            bool on = i == sel;
            if (on) using (var hi = Fill(new SKColor(0x3D, 0xDC, 0x97, 0x2E))) c.DrawRoundRect(r, 16, 16, hi);
            else if (i + 1 < Math.Min(rows.Count, scroll + AchRowsShown) && i + 1 != sel)
                c.DrawRect(r.Left + 24, r.Bottom + gap / 2 - 0.5f, r.Width - 48, 1, sep);

            // Icon (grey while locked).
            var iconRect = new SKRect(r.Left + 16, r.MidY - 32, r.Left + 80, r.MidY + 32);
            if (AchievementIcon(a.IconUrl) is { } img)
            {
                c.Save();
                using (var clip = new SKRoundRect(iconRect, 12, 12)) c.ClipRoundRect(clip, antialias: true);
                using var ip = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
                if (!a.Unlocked) ip.ColorFilter = SKColorFilter.CreateColorMatrix(Grey);
                c.DrawImage(img, iconRect, ip);
                c.Restore();
            }
            else
            {
                using (var tile = Fill(a.Unlocked ? Accent.WithAlpha(0x38) : Tile)) c.DrawRoundRect(iconRect, 12, 12, tile);
                using var ring = new SKPaint { Color = a.Unlocked ? Accent : Faint, IsStroke = true, StrokeWidth = 3, IsAntialias = true };
                c.DrawCircle(iconRect.MidX, iconRect.MidY - 4, 13, ring);
                c.DrawLine(iconRect.MidX, iconRect.MidY + 9, iconRect.MidX, iconRect.MidY + 18, ring);
                c.DrawLine(iconRect.MidX - 9, iconRect.MidY + 19, iconRect.MidX + 9, iconRect.MidY + 19, ring);
            }

            // Right: gamerscore, and when it unlocked or how far along it is.
            float colRight = r.Right - 24;
            string score = a.Gamerscore > 0 ? $"{a.Gamerscore}G" : "";
            scoreF.Color = a.Unlocked ? Accent : Text;
            c.DrawText(score, colRight - scoreF.MeasureText(score), r.MidY - 5, scoreF);
            string status = AchievementList.Status(a, today);
            statF.Color = a.Unlocked ? Muted : AchievementList.InProgress(a) ? Text : Faint;
            float sw = statF.MeasureText(status);
            c.DrawText(status, colRight - sw, r.MidY + 26, statF);
            float textRight = colRight - Math.Max(scoreF.MeasureText(score), sw) - 32;
            if (!a.Unlocked && a.ProgressTarget is > 0)
            {
                // A small bar to the left of "34 / 50".
                var pb = new SKRect(colRight - sw - 16 - 150, r.MidY + 16, colRight - sw - 16, r.MidY + 24);
                using (var track = Fill(new SKColor(0x2C, 0x32, 0x3B))) c.DrawRoundRect(pb, 4, 4, track);
                double f = AchievementList.Fraction(a);
                if (f > 0) using (var fill = Fill(Accent)) c.DrawRoundRect(new SKRect(pb.Left, pb.Top, pb.Left + Math.Max(8, (float)(pb.Width * f)), pb.Bottom), 4, 4, fill);
                textRight = pb.Left - 24;
            }

            // Name and description.
            float tx = iconRect.Right + 24;
            nameF.Color = on ? Accent : Text;
            c.DrawText(Trim(a.Name.Length > 0 ? a.Name : AchievementList.SecretText, nameF, textRight - tx), tx, r.MidY - 5, nameF);
            string desc = AchievementList.Description(a);
            descF.Color = !a.Unlocked && a.IsSecret ? Faint : Muted;
            c.DrawText(Trim(desc, descF, textRight - tx), tx, r.MidY + 26, descF);
        }

        // Scroll bar, when there are more than fit.
        if (scrolls)
        {
            var track = new SKRect(right - 6, listRect.Top, right, listRect.Bottom - gap);
            using (var t = Fill(Tile)) c.DrawRoundRect(track, 3, 3, t);
            float h = Math.Max(40, track.Height * AchRowsShown / rows.Count), at = track.Top + (track.Height - h) * scroll / Math.Max(1, rows.Count - AchRowsShown);
            using (var thumb = Fill(Muted)) c.DrawRoundRect(new SKRect(track.Left, at, track.Right, at + h), 3, 3, thumb);
        }

        using (var hint = Font(Regular, 20, Faint))
            DrawHint(c, $"D-pad or arrows  move   ·   {Btn("LB")} / {Btn("RB")}  page   ·   {Btn("A")}  on the switch shows or hides unlocked   ·   {Btn("B")}  back to the menu", lx, py + ph - 44, hint);
        lock (_gate) { _aHits.Clear(); _aHits.AddRange(hits); _aPanelRect = panel; }
    }
}
