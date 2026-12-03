using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>One way to play a game: installed here, from a console or PC, or the cloud.</summary>
public sealed class PlayOptionViewModel(HomeTileViewModel tile, bool first)
{
    public HomeTileViewModel Tile { get; } = tile;
    private HomeGame Game => Tile.Game;
    /// <summary>The one to start with: what you used last for this game, else the best.</summary>
    public bool IsFirst { get; } = first;
    public bool Ready => Game.Ready;
    public string Icon => Tile.SourceIcon;
    public string Title => Game.Source switch
    {
        GameSourceKind.Local when Tile.IsRom => $"Play the {Game.DeviceName} game",
        GameSourceKind.Local => "Play on " + LocalHomeSource.DeviceName.ToLowerInvariant().Replace("pc", "PC").Replace("mac", "Mac").Replace("deck", "Deck"),
        GameSourceKind.XboxCloud => "Play from the cloud",
        GameSourceKind.Owned => (Game.DeviceName == "GOG" ? "Install from GOG Galaxy" : "Install from " + Game.DeviceName),
        _ => "Stream from " + Game.DeviceName,
    };
    public string Detail => !Game.Ready && Game.Status is { Length: > 0 } s ? s
        : Game.Source switch
        {
            GameSourceKind.Local when Tile.IsRom => Game.Detail?.Split(" · ").Last() ?? "",
            GameSourceKind.Local => Game.Detail is { Length: > 0 } d ? d.Split(" · ")[0] : "Installed",
            GameSourceKind.XboxCloud => "Xbox Cloud Gaming",
            GameSourceKind.Xbox => "Xbox",
            GameSourceKind.Owned => "Yours, not installed",
            GameSourceKind.Pc => "Over your network",
            _ => Game.Status is { Length: > 0 } st ? st : "PlayStation",
        };
}

/// <summary>
/// A game's page, over whatever you were on: every way to play it, how long you've played, and your achievements.
/// Play time is Steam's own count plus what Vexel has timed elsewhere; achievements come from Xbox (when an account is
/// connected) or from what Steam keeps on this computer.
/// </summary>
public sealed partial class GameDetailViewModel(HomeViewModel home, PlayTimes times, Func<bool> xboxConnected, XboxService xbox, SettingsStore settings) : ObservableObject
{
    private IReadOnlyList<GameProgress>? _xboxGames;
    private DateTime _xboxAt;
    private int _version;
    private readonly RetroAchievements _retro = new();

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArt))] public partial Bitmap? Art { get; set; }
    public bool HasArt => Art is not null;
    public ObservableCollection<PlayOptionViewModel> Options { get; } = [];
    [ObservableProperty] public partial string TimePlayed { get; set; } = "";
    [ObservableProperty] public partial string LastPlayed { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAchievements), nameof(AchievementText), nameof(AchievementPercent), nameof(HasRecent))]
    public partial AchievementSummary? Achievements { get; set; }
    [ObservableProperty] public partial bool LoadingAchievements { get; set; }
    public bool HasAchievements => Achievements is not null;
    public bool HasRecent => Achievements is { Recent.Count: > 0 };
    public string AchievementText => Achievements is { } a ? $"{a.Unlocked} of {a.Total}" : "";
    public double AchievementPercent => Achievements is { Total: > 0 } a ? 100.0 * a.Unlocked / a.Total : 0;

    private HomeTileViewModel? _tile;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FavouriteText))] public partial bool IsFavourite { get; set; }
    public string FavouriteText => IsFavourite ? "Favourite" : "Add to favourites";
    [RelayCommand] private void ToggleFavourite() { if (_tile is { } t) IsFavourite = home.Shelf.ToggleFavourite(HomeViewModel.ShelfKey(t.Game)); }
    /// <summary>Set by the shell: collections, artwork, uninstalling.</summary>
    public Action<HomeTileViewModel>? ShowMore { get; set; }
    [RelayCommand] private void More() { if (_tile is { } t) ShowMore?.Invoke(t); }

    /// <summary>Set by the shell: close this page (its other panels close the same way).</summary>
    public Action? Close { get; set; }

    public void Open(HomeTileViewModel tile)
    {
        int v = ++_version;
        Title = tile.Title;
        _tile = tile;
        IsFavourite = home.Shelf.IsFavourite(HomeViewModel.ShelfKey(tile.Game));
        var options = home.OptionsFor(tile);
        var first = options.FirstOrDefault(o => o.Ready) ?? options[0];
        SyncDownload();
        Options.Clear();
        foreach (var o in options) Options.Add(new PlayOptionViewModel(o, o == first));
        // Steam counts its own; everything else is what Vexel timed.
        var local = home.InstalledFor(tile.Title);
        var played = (local is not null ? local.Playtime ?? TimeSpan.Zero : OwnedTime?.Invoke(tile.Title) ?? TimeSpan.Zero) + times.For(tile.Title);
        LastPlayed = options.Select(o => home.When(o.Game)).Max() is { } at ? Capital(CouchViewModel.Ago(at)) : "Not yet";
        // Played somewhere that doesn't say for how long: a dash, not "Not yet".
        TimePlayed = played.TotalMinutes < 1 && LastPlayed != "Not yet" ? "–" : Hours(played);
        Achievements = null;
        LoadingAchievements = false;
        Art = null;
        IsOpen = true;
        _ = LoadArtAsync(v, options.Prepend(tile));
        Takes = Demo ? "20 h" : "";
        if (!Demo && Igdb is { On: true } igdb) _ = LoadTimeAsync(v, igdb, tile.Title);
        if (Demo) Achievements = new(27, 45, [new("First Light", "Reach the top of the old tower", DateTimeOffset.Now.AddDays(-1)), new("Night Owl", "Finish a race after midnight", DateTimeOffset.Now.AddDays(-3))]);
        else _ = LoadAchievementsAsync(v, tile.Title, local);
    }

    private static bool Demo => Environment.GetEnvironmentVariable("XSTREAM_DEMO_COUCH") is { Length: > 0 };

    /// <summary>What a store is downloading for this game (set by the shell).</summary>
    public Func<string, DownloadItem?>? FindDownload { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDownloading))] public partial DownloadItem? Download { get; set; }
    public bool IsDownloading => Download is not null;
    public void SyncDownload() => Download = _tile is { Game.App: false } ? FindDownload?.Invoke(Title) : null;

    /// <summary>Its store's count for a game that isn't installed (set by the shell).</summary>
    public Func<string, TimeSpan>? OwnedTime { get; set; }

    /// <summary>Opens the store that's downloading it (set by the shell).</summary>
    public Action<DownloadItem>? OpenDownload { get; set; }
    [RelayCommand] private void ManageDownload() { if (Download is { } d) OpenDownload?.Invoke(d); }

    public Igdb? Igdb { get; set; }
    /// <summary>How long it takes to finish ("20 h"), when IGDB says.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTakes))] public partial string Takes { get; set; } = "";
    public bool HasTakes => Takes.Length > 0;
    private async Task LoadTimeAsync(int v, Igdb igdb, string title)
    {
        if (await igdb.HoursAsync(title) is { } h && v == _version) Takes = Hours(TimeSpan.FromHours(h));
    }

    private async Task LoadArtAsync(int v, IEnumerable<HomeTileViewModel> tiles)
    {
        var path = tiles.Select(t => t.ChosenArt).Concat(tiles.Select(t => t.Game.HeroPath)).Concat(tiles.Select(t => t.Game.ArtPath)).FirstOrDefault(p => p is not null && File.Exists(p));
        if (path is null) return;
        try
        {
            var bmp = await Task.Run(() => { using var f = File.OpenRead(path); return Bitmap.DecodeToWidth(f, 1400); });
            if (v == _version) Art = bmp; else bmp.Dispose();
        }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException) { }
    }

    private async Task LoadAchievementsAsync(int v, string title, InstalledGame? local)
    {
        LoadingAchievements = true;
        try
        {
            AchievementSummary? found = null;
            if (local is not null && local.Id.StartsWith("steam:", StringComparison.Ordinal))
                found = await Task.Run(() => SteamAchievements.Find(local.Id["steam:".Length..], XStream.Core.Steam.SteamShortcuts.SteamRoots()));
            // An emulated game: RetroAchievements, with your key.
            if (local is { Store: LocalStore.Emulator })
                found = await _retro.FindAsync(ServiceKeys.Get(ServiceKeys.RetroUser), ServiceKeys.Get(ServiceKeys.RetroKey), title, local.System);
            // GOG Galaxy keeps counts for its own games and those of platforms connected to it.
            else if ((found is null || found.Unlocked == 0) && GalaxyDb.Path is { } galaxy)
                try { found = await Task.Run(() => GalaxyDb.Achievements(galaxy, title)) is { } g && g.Unlocked > (found?.Unlocked ?? -1) ? g : found; }
                catch (Exception e) { StreamLauncher.Trace("Game page: GOG Galaxy: " + e.Message); }
            if (local is not { Store: LocalStore.Emulator } && (found is null || found.Unlocked == 0) && xboxConnected())
            {
                if (_xboxGames is null || DateTime.UtcNow - _xboxAt > TimeSpan.FromMinutes(10))
                {
                    _xboxGames = await xbox.Social.GetGamesAsync(settings.Current.Locale, 100);
                    _xboxAt = DateTime.UtcNow;
                }
                string key = GameLibrary.NameKey(title);
                if (_xboxGames.FirstOrDefault(g => GameLibrary.NameKey(g.Name) == key) is { } g)
                {
                    var list = await xbox.Social.GetAchievementsAsync(g.TitleId, settings.Current.Locale);
                    if (list.Count > 0 && (found is null || list.Any(a => a.Unlocked)))
                        found = new(list.Count(a => a.Unlocked), list.Count, list.Where(a => a.Unlocked).OrderByDescending(a => a.UnlockedAt).Take(3)
                            .Select(a => new UnlockedAchievement(a.Name, a.Description, a.UnlockedAt)).ToList());
                }
            }
            if (v == _version) Achievements = found;
        }
        catch (Exception e) { StreamLauncher.Trace("Game page: achievements: " + e.Message); } // the page is fine without them
        finally { if (v == _version) LoadingAchievements = false; }
    }

    [RelayCommand]
    private async Task Play(PlayOptionViewModel? o)
    {
        if (o is not { Ready: true }) return;
        Close?.Invoke();
        await home.PlayNowAsync(o.Tile);
    }

    /// <summary>"12 h", "45 min", "Not played yet". Public for tests.</summary>
    public static string Hours(TimeSpan t) => t.TotalMinutes < 1 ? "Not yet" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min"
        : t.TotalHours < 10 ? $"{t.TotalHours.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} h" : $"{Math.Round(t.TotalHours)} h";
    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
