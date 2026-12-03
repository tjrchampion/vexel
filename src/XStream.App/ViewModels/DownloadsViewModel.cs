using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>One game a store is downloading, installing or updating.</summary>
public sealed partial class DownloadItem(GameDownload d) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(State), nameof(Detail), nameof(HasPercent), nameof(Percent), nameof(Line), nameof(Dim))]
    public partial GameDownload Game { get; set; } = d;
    /// <summary>The controller lands here.</summary>
    [ObservableProperty] public partial bool IsFirst { get; set; }
    public string Title => Game.Title;
    /// <summary>"Downloading 42%".</summary>
    public string State => Downloads.Short(Game);
    /// <summary>"Steam · 3.1 of 12 GB · 24 MB/s · about 6 min left".</summary>
    public string Detail => string.Join(" · ", new[] { InstalledGames.StoreName(Game.Store), Downloads.Detail(Game) }.Where(s => s.Length > 0));
    /// <summary>The button on a game's page: "Open in Steam".</summary>
    public string OpenText => "Pause or cancel in " + InstalledGames.StoreName(Game.Store);
    /// <summary>On a game's page.</summary>
    public string Line => State + " · " + Detail;
    public bool HasPercent => Game.Percent is not null;
    public double Percent => (Game.Percent ?? 0) * 100;
    /// <summary>Not moving: its bar is grey.</summary>
    public bool Dim => Game.State is DownloadState.Paused or DownloadState.Queued;
}

/// <summary>
/// What the stores on this computer are downloading: on the game's tile and page, and in one list (in the menu while there
/// is anything). Looked at every few seconds while something's under way, else every half minute. Pausing and cancelling
/// are the store's own.
/// </summary>
public sealed partial class DownloadsViewModel : ObservableObject
{
    private static readonly TimeSpan Busy = TimeSpan.FromSeconds(4), Quiet = TimeSpan.FromSeconds(30);
    private readonly LocalHomeSource _local;
    private readonly HomeViewModel _home;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<string, (GameDownload Game, DateTime Until)> _finishing = [];
    private bool _looking;
    /// <summary>Something's just been asked for: look often until it shows up.</summary>
    private DateTime _eager;

    public DownloadsViewModel(LocalHomeSource local, HomeViewModel home)
    {
        (_local, _home) = (local, home);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Quiet };
        _timer.Tick += (_, _) => _ = LookAsync();
        home.Download = title => Find(title);
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_DOWNLOADS") is { Length: > 0 } demo) { DispatcherTimer.RunOnce(() => Demo(demo), TimeSpan.FromSeconds(2)); return; }
        if (LocalHomeSource.InDemo) return;
        local.Installing += () => { _eager = DateTime.UtcNow.AddMinutes(3); _timer.Interval = Busy; _ = LookAsync(); };
        local.Changed += () => _ = LookAsync();
        _timer.Start();
    }

    public ObservableCollection<DownloadItem> Items { get; } = [];
    public bool Any => Items.Count > 0;
    [ObservableProperty] public partial bool IsOpen { get; set; }
    /// <summary>A game's just finished (true: it was an update).</summary>
    public event Action<GameDownload, bool>? Finished;
    /// <summary>The list, or how far something's got, changed.</summary>
    public event Action? Changed;

    public void Open() { IsOpen = true; if (_timer.IsEnabled) _ = LookAsync(); }

    [RelayCommand]
    private void OpenStore(DownloadItem? d)
    {
        if (d is null) return;
        try { InstalledGames.Start(d.Game.Open); _local.Say($"Opening {InstalledGames.StoreName(d.Game.Store)}…"); }
        catch (Exception e) { _local.Say($"Couldn't open it: {e.Message}"); }
    }

    public DownloadItem? Find(string title) => Items.Count == 0 ? null : GameLibrary.NameKey(title) is { Length: > 0 } k ? Items.FirstOrDefault(i => GameLibrary.NameKey(i.Title) == k) : null;

    private async Task LookAsync()
    {
        if (_looking) return;
        _looking = true;
        try
        {
            var found = _local.Found;
            Show(await Task.Run(() => Downloads.Scan(LocalPaths.ForThisComputer(), found, StreamLauncher.Trace)));
        }
        catch (Exception e) { StreamLauncher.Trace("Downloads: " + e.Message); }
        finally { _looking = false; }
    }

    private void Show(IReadOnlyList<GameDownload> now)
    {
        // Gone from the list: done, or cancelled. It's done if the game's here now (new), or it had all but got there (an update).
        foreach (var gone in Items.Where(i => now.All(d => d.Id != i.Game.Id)).Select(i => i.Game).ToList())
        {
            if (gone.Update && gone.Percent is not >= 0.9 && gone.State != DownloadState.Installing) continue;
            _finishing[gone.Id] = (gone, DateTime.UtcNow.AddMinutes(3));
            _local.Refresh();
        }
        foreach (var (id, f) in _finishing.ToList())
        {
            bool here = _local.Found.Any(g => g.Id == id);
            if (!here && DateTime.UtcNow < f.Until && now.All(d => d.Id != id)) continue;
            _finishing.Remove(id);
            if (here && now.All(d => d.Id != id)) Finished?.Invoke(f.Game, f.Game.Update);
        }
        bool had = Any;
        for (int i = Items.Count - 1; i >= 0; i--) if (now.All(d => d.Id != Items[i].Game.Id)) Items.RemoveAt(i);
        for (int i = 0; i < now.Count; i++)
        {
            int at = -1;
            for (int j = 0; j < Items.Count; j++) if (Items[j].Game.Id == now[i].Id) at = j;
            if (at < 0) { Items.Insert(Math.Min(i, Items.Count), new DownloadItem(now[i])); continue; }
            if (Items[at].Game != now[i]) Items[at].Game = now[i];
            if (at != i && i < Items.Count) Items.Move(at, i);
        }
        for (int i = 0; i < Items.Count; i++) Items[i].IsFirst = i == 0;
        var every = Items.Any(i => !i.Dim) || _finishing.Count > 0 || IsOpen || DateTime.UtcNow < _eager ? Busy : Quiet;
        if (_timer.Interval != every) _timer.Interval = every;
        if (had != Any) OnPropertyChanged(nameof(Any));
        if (had || Any) { _home.ShowDownloads(); Changed?.Invoke(); }
    }

    /// <summary>XSTREAM_DEMO_DOWNLOADS (testing): samples, two of them games on show. "open": the list.</summary>
    private void Demo(string what)
    {
        string[] t = ["Halo Infinite", "Forza Horizon 5"];
        Show([
            new("steam:1", t[0], LocalStore.Steam, DownloadState.Downloading, false, 0.42, 5_040_000_000, 12_000_000_000, 24e6),
            new("xboxapp:2", t[1], LocalStore.Xbox, DownloadState.Installing, true, 0.91),
            new("epic:3", "Copper Canyon", LocalStore.Epic, DownloadState.Installing, false),
            new("heroic:gog:4", "The Quiet Orchard", LocalStore.Heroic, DownloadState.Queued, false),
            new("battlenet:5", "Ironkeep", LocalStore.BattleNet, DownloadState.Paused, true, 0.17, 850_000_000, 5_000_000_000)]);
        if (what == "open") DispatcherTimer.RunOnce(() => IsOpen = true, TimeSpan.FromSeconds(6));
        else if (what == "game") DispatcherTimer.RunOnce(() => { if (_home.Find(t[0], 1).FirstOrDefault() is { } tile) _home.ShowDetails?.Invoke(tile); }, TimeSpan.FromSeconds(2));
    }
}
