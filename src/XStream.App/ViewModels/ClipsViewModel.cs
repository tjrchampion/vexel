using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Captures;
using XStream.Core.Video;
using XStream.Player;

namespace XStream.App.ViewModels;

/// <summary>One screenshot or clip in the Clips page's grid.</summary>
public sealed partial class CaptureItemViewModel(Capture capture) : ObservableObject
{
    public Capture Capture { get; private set; } = capture;
    public string Path => Capture.Path;
    public bool IsVideo => Capture.IsVideo;
    public bool IsAchievement => Capture.Kind == CaptureKind.Achievement;
    public string Title => Capture.Info.Achievement is { Length: > 0 } a ? a : Capture.Name.StartsWith("Vexel ", StringComparison.Ordinal)
        ? Capture.Kind switch { CaptureKind.Screenshot => "Screenshot", CaptureKind.Achievement => "Achievement", _ => "Clip" }
        : Capture.Name;
    public string When => ClipsViewModel.FriendlyDate(Capture.At);
    /// <summary>The corner label: a clip's length, "Achievement", or nothing for a screenshot.</summary>
    public string Badge => Capture.Kind switch
    {
        CaptureKind.Achievement => Capture.Info.Gamerscore is > 0 and var g ? $"{g}G" : "Achievement",
        CaptureKind.Clip => Capture.Info.Seconds is { } s ? ClipsViewModel.Time(s * 1000) : "Clip",
        _ => "",
    };
    public bool HasBadge => Badge.Length > 0;
    public string Tip => $"{Title} · {When}";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasThumb))] public partial Bitmap? Thumb { get; set; }
    public bool HasThumb => Thumb is not null;

    public void Replace(Capture c)
    {
        Capture = c;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>One game's captures (a heading and a grid).</summary>
public sealed class CaptureGroupViewModel(string game, List<CaptureItemViewModel> items)
{
    public string Game { get; } = game;
    public string Count { get; } = items.Count == 1 ? "1 capture" : $"{items.Count} captures";
    public List<CaptureItemViewModel> Items { get; } = items;
}

/// <summary>
/// The Clips page: screenshots, clips and achievement clips from Pictures › Vexel and Videos › Vexel, newest first and
/// filed by game; a viewer that shows a picture full size or plays a clip (no sound), trims a clip into a copy, and
/// shows, copies, renames or deletes a capture.
/// </summary>
public sealed partial class ClipsViewModel : ObservableObject
{
    public const string AllGames = "All games";

    private List<Capture> _all = [];
    private readonly Dictionary<string, Bitmap?> _thumbs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _thumbLimit = new(2);
    private bool _loading;

    /// <summary>Where captures are read from: the stream's folders, or XSTREAM_DEMO_CLIPS (testing) with sample captures.</summary>
    public static IReadOnlyList<string> Folders()
    {
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_CLIPS") is { Length: > 0 } demo) return [demo];
        var list = new List<string>();
        try { list.Add(Screenshots.Folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { list.Add(Clips.Folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return list;
    }

    public ObservableCollection<CaptureGroupViewModel> Groups { get; } = [];
    public ObservableCollection<string> GameOptions { get; } = [AllGames];

    [ObservableProperty] public partial CaptureFilter Filter { get; set; } = CaptureFilter.All;
    [ObservableProperty] public partial string SelectedGame { get; set; } = AllGames;
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial string EmptyTitle { get; set; } = "No captures yet";
    [ObservableProperty] public partial string Summary { get; set; } = "";

    public string FilterName => Filter.ToString();

    partial void OnFilterChanged(CaptureFilter value) { OnPropertyChanged(nameof(FilterName)); Rebuild(); }
    partial void OnSelectedGameChanged(string value) { if (!_loading) Rebuild(); }

    [RelayCommand] private void ShowFilter(string name) { if (Enum.TryParse<CaptureFilter>(name, out var f)) Filter = f; }

    /// <summary>The page was opened: look again (a stream may have saved something new).</summary>
    public void Opened() => _ = RefreshAsync();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        var folders = Folders();
        _all = await Task.Run(() =>
        {
            if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_CLIPS") is { Length: > 0 } demo) ClipsDemo.EnsureSamples(demo);
            return CaptureLibrary.Scan(folders);
        });
        _loading = true;
        var games = CaptureLibrary.Games(_all);
        string keep = games.Contains(SelectedGame) ? SelectedGame : AllGames;
        GameOptions.Clear();
        GameOptions.Add(AllGames);
        foreach (var g in games) GameOptions.Add(g);
        SelectedGame = keep;
        _loading = false;
        Rebuild();
        DemoOpen();
    }

    // XSTREAM_DEMO_OPEN=3 (testing, with XSTREAM_DEMO_CLIPS): open the third capture in the viewer, once;
    // XSTREAM_DEMO_TRIM=5-20 also sets a clip's trim to 5..20 s.
    private bool _demoOpened;
    private void DemoOpen()
    {
        if (_demoOpened || Environment.GetEnvironmentVariable("XSTREAM_DEMO_CLIPS") is not { Length: > 0 }
            || !int.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_OPEN"), out int n)) return;
        _demoOpened = true;
        if (Groups.SelectMany(g => g.Items).ElementAtOrDefault(n - 1) is not { } item) return;
        Open(item);
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_TRIM")?.Split('-') is [var a, var b] && double.TryParse(a, out double from) && double.TryParse(b, out double to))
        {
            TrimEnd = to;
            TrimStart = from;
        }
    }

    private void Rebuild()
    {
        string? game = SelectedGame == AllGames ? null : SelectedGame;
        var groups = CaptureLibrary.Group(_all, Filter, game);
        Groups.Clear();
        foreach (var (name, items) in groups)
            Groups.Add(new CaptureGroupViewModel(name, items.Select(Item).ToList()));
        int shots = _all.Count(c => c.Kind == CaptureKind.Screenshot), clips = _all.Count - shots;
        Summary = _all.Count == 0 ? "" : $"{Plural(shots, "screenshot")} · {Plural(clips, "clip")}";
        IsEmpty = Groups.Count == 0;
        EmptyTitle = _all.Count == 0 ? "No captures yet" : "Nothing matches";
    }

    private CaptureItemViewModel Item(Capture c)
    {
        var item = new CaptureItemViewModel(c);
        if (_thumbs.TryGetValue(c.Path, out var bmp)) item.Thumb = bmp;
        else _ = LoadThumbAsync(item);
        return item;
    }

    private async Task LoadThumbAsync(CaptureItemViewModel item)
    {
        string path = item.Path;
        await _thumbLimit.WaitAsync();
        try
        {
            var bmp = await Task.Run(() => Thumbnail(path));
            _thumbs[path] = bmp;
            if (item.Path == path) item.Thumb = bmp;
        }
        finally { _thumbLimit.Release(); }
    }

    /// <summary>
    /// A capture's thumbnail: a screenshot shrunk as it loads; a clip's saved thumbnail, or (older clips) its first
    /// frame, decoded now and saved for next time.
    /// </summary>
    private static Bitmap? Thumbnail(string path)
    {
        try
        {
            if (CaptureLibrary.FromName(path).Kind == CaptureKind.Screenshot)
            {
                using var s = File.OpenRead(path);
                return Bitmap.DecodeToWidth(s, 480, BitmapInterpolationMode.MediumQuality);
            }
            string thumb = CaptureFiles.ThumbnailPath(path);
            if (!File.Exists(thumb))
            {
                using var preview = ClipPreview.Open(path);
                if (preview.Thumbnail() is not { } t || !Screenshots.SaveThumbnail(t.Rgba, t.Width, t.Height, path)) return null;
            }
            using var f = File.OpenRead(thumb);
            return new Bitmap(f);
        }
        catch (Exception) { return null; } // unreadable file, no decoder: the tile shows an icon instead
    }

    // ---- Viewer ----

    private ClipPlayer? _player;
    private List<double> _keyframes = [];
    private bool _settingTrim;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsViewing), nameof(ViewingVideo), nameof(ViewingPicture))]
    public partial CaptureItemViewModel? Selected { get; set; }
    public bool IsViewing => Selected is not null;
    public bool ViewingVideo => Selected?.IsVideo == true;
    public bool ViewingPicture => Selected is { IsVideo: false };

    [ObservableProperty] public partial Bitmap? ViewImage { get; set; }
    [ObservableProperty] public partial string ViewTitle { get; set; } = "";
    [ObservableProperty] public partial string ViewDetails { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool StatusBad { get; set; }

    // Playing and trimming (clips).
    [ObservableProperty] public partial bool CanPlay { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlayText))] public partial bool IsPlaying { get; set; }
    public string PlayText => IsPlaying ? "Pause" : "Play";
    [ObservableProperty] public partial double DurationSeconds { get; set; } = 1;
    [ObservableProperty] public partial double PositionSeconds { get; set; }
    [ObservableProperty] public partial string PositionText { get; set; } = "";
    [ObservableProperty] public partial double TrimStart { get; set; }
    [ObservableProperty] public partial double TrimEnd { get; set; } = 1;
    [ObservableProperty] public partial string TrimText { get; set; } = "";
    [ObservableProperty] public partial bool IsTrimmed { get; set; }
    [ObservableProperty] public partial bool IsSaving { get; set; }

    // Rename and delete.
    [ObservableProperty] public partial bool IsRenaming { get; set; }
    [ObservableProperty] public partial string RenameText { get; set; } = "";
    [ObservableProperty] public partial bool ConfirmingDelete { get; set; }

    [RelayCommand]
    private void Open(CaptureItemViewModel? item)
    {
        if (item is null) return;
        CloseViewer();
        Selected = item;
        ViewTitle = item.Title;
        ViewDetails = Details(item.Capture);
        ViewImage = item.Thumb;
        Status = "";
        if (!item.IsVideo) { _ = LoadFullAsync(item); return; }
        try
        {
            var player = _player = ClipPlayer.Open(item.Path);
            // Pictures already on their way from a clip that's since been closed are dropped.
            player.FrameShown += (bmp, at) => { if (_player == player) { ViewImage = bmp; PositionSeconds = at / 1000; PositionText = $"{Time(at)} / {Time(player.DurationMs)}"; } };
            player.PlayingChanged += playing => { if (_player == player) IsPlaying = playing; };
            _keyframes = ClipTrim.Keyframes(_player.Frames);
            DurationSeconds = Math.Max(0.1, _player.DurationMs / 1000);
            _settingTrim = true;
            TrimStart = 0; TrimEnd = DurationSeconds;
            _settingTrim = false;
            CanPlay = true;
            UpdateTrimText();
        }
        catch (Exception ex)
        {
            CanPlay = false;
            Say(ex is InvalidDataException ? "Vexel can't read this clip. Open plays it in your video player." : "Can't play clips here on this computer. Open plays it in your video player.", bad: true);
        }
    }

    private async Task LoadFullAsync(CaptureItemViewModel item)
    {
        var bmp = await Task.Run(() =>
        {
            try { using var s = File.OpenRead(item.Path); return new Bitmap(s); }
            catch (Exception) { return null; }
        });
        if (Selected == item && bmp is not null) ViewImage = bmp;
    }

    private static string Details(Capture c)
    {
        var parts = new List<string> { c.GameLabel, FriendlyDate(c.At) };
        if (c.Info.Seconds is { } s) parts.Add(Time(s * 1000));
        if (c.Info.Console is { Length: > 0 } con) parts.Add(con);
        parts.Add(c.Bytes >= 1_000_000 ? $"{c.Bytes / 1e6:F1} MB" : $"{Math.Max(1, c.Bytes / 1000)} KB");
        return string.Join(" · ", parts);
    }

    [RelayCommand]
    private void CloseViewer()
    {
        _player?.Dispose();
        _player = null;
        Selected = null;
        ViewImage = null;
        IsPlaying = false; CanPlay = false; IsTrimmed = false;
        IsRenaming = false; ConfirmingDelete = false;
        PositionText = ""; PositionSeconds = 0;
    }

    /// <summary>B on the controller / Escape: cancel a rename or delete, or close the viewer. False if there was nothing to close.</summary>
    public bool Back()
    {
        if (IsRenaming) { IsRenaming = false; return true; }
        if (ConfirmingDelete) { ConfirmingDelete = false; return true; }
        if (IsViewing) { CloseViewer(); return true; }
        return false;
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (_player is null) return;
        if (_player.IsPlaying) { _player.Pause(); return; }
        double from = PositionSeconds;
        if (from < TrimStart - 0.05 || from >= TrimEnd - 0.1) from = TrimStart;
        _player.Play(from * 1000, TrimEnd * 1000);
    }

    // The start can only be a keyframe: snap to the nearest, and always move at least one keyframe in the direction
    // asked (so the controller's left/right steps through them).
    partial void OnTrimStartChanged(double oldValue, double newValue)
    {
        if (_settingTrim || _player is null) return;
        double ms = newValue * 1000, snapped = _keyframes.Count == 0 ? 0 : _keyframes.MinBy(k => Math.Abs(k - ms));
        if (Math.Abs(snapped - oldValue * 1000) < 1 && Math.Abs(newValue - oldValue) > 1e-6)
            snapped = newValue > oldValue ? _keyframes.FirstOrDefault(k => k > oldValue * 1000 + 1, snapped) : _keyframes.LastOrDefault(k => k < oldValue * 1000 - 1, snapped);
        if (snapped / 1000 > TrimEnd - 0.5) snapped = _keyframes.LastOrDefault(k => k / 1000 <= TrimEnd - 0.5, 0);
        _settingTrim = true;
        TrimStart = snapped / 1000;
        _settingTrim = false;
        _player.Seek(snapped);
        UpdateTrimText();
    }

    partial void OnTrimEndChanged(double value)
    {
        if (_settingTrim || _player is null) return;
        if (value < TrimStart + 0.5) { _settingTrim = true; TrimEnd = Math.Min(DurationSeconds, TrimStart + 0.5); _settingTrim = false; }
        _player.Seek(TrimEnd * 1000 - 1);
        UpdateTrimText();
    }

    private void UpdateTrimText()
    {
        IsTrimmed = TrimStart > 0.01 || TrimEnd < DurationSeconds - 0.05;
        TrimText = IsTrimmed
            ? $"Keeps {Time(TrimStart * 1000)} to {Time(TrimEnd * 1000)} ({Time((TrimEnd - TrimStart) * 1000)})"
            : _keyframes.Count > 1 ? "The start moves in steps: a clip can only start at a keyframe" : "Pick a part to keep";
    }

    [RelayCommand]
    private async Task SaveTrimAsync()
    {
        if (Selected is not { IsVideo: true } item || !IsTrimmed || IsSaving) return;
        IsSaving = true;
        double from = TrimStart * 1000, to = TrimEnd * 1000;
        try
        {
            var (dest, secs) = await Task.Run(() =>
            {
                string d = CaptureLibrary.TrimmedPath(item.Path);
                using var r = Mp4Reader.Open(item.Path);
                double s = ClipTrim.Save(r, d, from, to);
                if (s > 0)
                {
                    CaptureFiles.Write(d, item.Capture.Info with { Seconds = Math.Round(s, 2), At = DateTime.Now });
                    if (File.Exists(CaptureFiles.ThumbnailPath(item.Path))) File.Copy(CaptureFiles.ThumbnailPath(item.Path), CaptureFiles.ThumbnailPath(d), true);
                }
                return (d, s);
            });
            if (secs <= 0) { Say("That part is too short to save.", bad: true); return; }
            await RefreshAsync();
            Say($"Saved a {Time(secs * 1000)} copy: {System.IO.Path.GetFileName(dest)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Say("Couldn't save the trimmed copy: " + ex.Message, bad: true);
        }
        finally { IsSaving = false; }
    }

    [RelayCommand]
    private void OpenExternally() { if (Selected is { } s) Platform.Open(s.Path); }

    [RelayCommand]
    private void ShowInFolder() { if (Selected is { } s) Platform.Reveal(s.Path); }

    [RelayCommand]
    private async Task CopyAsync()
    {
        if (Selected is not { } s) return;
        bool ok = s.IsVideo ? await CaptureClipboard.CopyFileAsync(s.Path) : await CaptureClipboard.CopyImageAsync(s.Path);
        Say(ok ? (s.IsVideo ? "Copied the clip: paste it into a folder or chat" : "Copied the picture") : "Couldn't copy it on this computer", bad: !ok);
    }

    [RelayCommand]
    private void StartRename()
    {
        if (Selected is not { } s) return;
        ConfirmingDelete = false;
        RenameText = s.Capture.Name;
        IsRenaming = true;
    }

    [RelayCommand]
    private async Task ConfirmRenameAsync()
    {
        if (Selected is not { } s) return;
        bool wasPlaying = _player is not null;
        try
        {
            if (CaptureLibrary.CleanName(RenameText) is null) { Say("Type a name.", bad: true); return; }
            _player?.Dispose(); _player = null; // Windows won't rename a file that's open
            string to = CaptureLibrary.Rename(s.Path, RenameText);
            IsRenaming = false;
            if (_thumbs.Remove(s.Path, out var bmp)) _thumbs[to] = bmp;
            await RefreshAsync();
            var item = Groups.SelectMany(g => g.Items).FirstOrDefault(i => i.Path == to);
            if (item is not null) Open(item);
            Say("Renamed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Say("Couldn't rename it: " + ex.Message, bad: true);
            if (wasPlaying && _player is null) Open(s);
        }
    }

    [RelayCommand] private void CancelRename() => IsRenaming = false;

    [RelayCommand] private void AskDelete() { IsRenaming = false; ConfirmingDelete = true; }
    [RelayCommand] private void CancelDelete() => ConfirmingDelete = false;

    [RelayCommand]
    private async Task ConfirmDeleteAsync()
    {
        if (Selected is not { } s) return;
        try
        {
            _player?.Dispose(); _player = null;
            CaptureLibrary.Delete(s.Path);
            _thumbs.Remove(s.Path);
            CloseViewer();
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConfirmingDelete = false;
            Say("Couldn't delete it: " + ex.Message, bad: true);
        }
    }

    [RelayCommand] private void OpenFolder() { if (Folders().FirstOrDefault(Directory.Exists) is { } f) Platform.Open(f); }

    private void Say(string text, bool bad = false)
    {
        Status = text;
        StatusBad = bad;
        DispatcherTimer.RunOnce(() => { if (Status == text) Status = ""; }, TimeSpan.FromSeconds(6));
    }

    // ---- Text ----

    /// <summary>"0:07", "1:30", "1:02:03".</summary>
    public static string Time(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, Math.Round(ms / 1000) * 1000));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    /// <summary>"Today, 21:04", "Yesterday, 18:30", "Thu 26 Nov, 18:30".</summary>
    public static string FriendlyDate(DateTime at)
    {
        var today = DemoToday ?? DateTime.Today;
        string day = at.Date == today ? "Today" : at.Date == today.AddDays(-1) ? "Yesterday" : at.ToString(at.Year == today.Year ? "ddd d MMM" : "d MMM yyyy");
        return $"{day}, {at:HH:mm}";
    }

    /// <summary>The demo's sample captures are dated 28 Nov 2026: "today" then, so the screenshot reads the same any day.</summary>
    private static DateTime? DemoToday => Environment.GetEnvironmentVariable("XSTREAM_DEMO_CLIPS") is { Length: > 0 } ? new DateTime(2026, 11, 28) : null;

    private static string Plural(int n, string word) => n == 1 ? $"1 {word}" : $"{n} {word}s";
}
