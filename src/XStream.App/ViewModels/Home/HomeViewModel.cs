using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels.Home;

/// <summary>One game tile on Home: the game, its source badge, and its art (decoded once, kept while the tile is).</summary>
public sealed partial class HomeTileViewModel : ObservableObject
{
    public HomeTileViewModel(HomeGame game, IAsyncRelayCommand<HomeTileViewModel> play)
    {
        Game = game;
        PlayCommand = play;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(DeviceName), nameof(Ready), nameof(Status), nameof(HasStatus), nameof(SubText))]
    public partial HomeGame Game { get; set; }

    public IAsyncRelayCommand<HomeTileViewModel> PlayCommand { get; }
    /// <summary>Take it off Home (installed games and added apps; see <see cref="CanRemove"/>).</summary>
    public IRelayCommand<HomeTileViewModel>? RemoveCommand { get; set; }
    [ObservableProperty] public partial bool CanRemove { get; set; }
    public string Key => Game.Key;
    public string Title => Game.Title;
    public string DeviceName => Game.DeviceName;
    public bool Ready => Game.Ready;
    public string? Status => Game.Status;
    public bool HasStatus => !string.IsNullOrEmpty(Game.Status);
    public GameSourceKind Source => Game.Source;
    /// <summary>Other ways to play it ("+2" beside the source).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ExtraText), nameof(HasExtra))] public partial int Extra { get; set; }
    public bool HasExtra => Extra > 0;
    public string ExtraText => $"+{Extra}";
    /// <summary>An emulated game: labelled with its system.</summary>
    public bool IsRom => Game.Key.StartsWith("local:rom:", StringComparison.Ordinal);
    public string SourceLabel => Game.App ? "App" : IsRom ? Game.DeviceName : HomeViewModel.Label(Game.Source);
    public string SourceIcon => IsRom ? "Icon.Cartridge" : HomeViewModel.Icon(Game.Source);
    public bool IsXbox => Game.Source == GameSourceKind.Xbox;
    public bool IsCloud => Game.Source == GameSourceKind.XboxCloud;
    public bool IsPc => Game.Source == GameSourceKind.Pc;
    public bool IsPlayStation => Game.Source == GameSourceKind.PlayStation;
    public bool IsLocal => Game.Source == GameSourceKind.Local;
    /// <summary>"Living Room", "Cloud", "Steam · 12 h played", or the status when it can't start right now.</summary>
    public string SubText => HasStatus && !Ready ? Status! : Game.Detail is { Length: > 0 } d ? d
        : Game.Source == GameSourceKind.XboxCloud ? "Xbox Cloud Gaming" : Game.DeviceName;

    /// <summary>Art for a tile: wide art fills it; tall box art sits in the middle over a dimmed copy of itself.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArt), nameof(ArtPending), nameof(ShowIcon))] public partial Bitmap? Art { get; set; }
    /// <summary>A preview game whose art is still on its way: the tile pulses (a skeleton) instead of showing an icon.</summary>
    public bool ArtPending => Game.Preview && Art is null;
    /// <summary>No art, and none coming: the source's icon.</summary>
    public bool ShowIcon => Art is null && !Game.Preview;
    [ObservableProperty] public partial bool ArtIsTall { get; set; }
    public bool HasArt => Art is not null;
    /// <summary>One of your favourites (a star on the tile).</summary>
    [ObservableProperty] public partial bool IsFavourite { get; set; }
    /// <summary>A store is downloading or updating it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDownloading))] public partial DownloadItem? Download { get; set; }
    public bool IsDownloading => Download is not null;
    /// <summary>The picture you chose for it.</summary>
    public string? ChosenArt { get; set; }
    [ObservableProperty] public partial bool IsFeatured { get; set; }

    private string? _loaded;
    private bool _asked;

    /// <summary>Loads (or reloads, when the source found better art) the tile's art.</summary>
    public async void LoadArt()
    {
        string? path = ChosenArt ?? Game.HeroPath ?? Game.ArtPath;
        if (path is null && Game.FindArt is { } find && !_asked)
        {
            _asked = true;
            try
            {
                var (art, hero) = await find();
                if (art is null && hero is null) return;
                Game = Game with { ArtPath = art, HeroPath = hero };
                path = hero ?? art;
            }
            catch { return; }
        }
        if (path is null || path == _loaded) return;
        _loaded = path;
        try
        {
            var bmp = await Task.Run(() => { using var f = File.OpenRead(path); return Bitmap.DecodeToWidth(f, 480); });
            if (_loaded != path) { bmp.Dispose(); return; }
            ArtIsTall = bmp.PixelSize.Height >= bmp.PixelSize.Width; // square art (an app icon) sits in the middle too
            Art = bmp;
        }
        catch { /* placeholder */ }
    }
}

/// <summary>A row of tiles on Home: one per device (or the cloud).</summary>
public sealed partial class HomeRowViewModel(string title, string icon, GameSourceKind kind, IRelayCommand? add = null) : ObservableObject
{
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public GameSourceKind Kind { get; } = kind;
    /// <summary>"Add an app" beside the title (the rows of things on this computer).</summary>
    public IRelayCommand? AddCommand { get; } = add;
    /// <summary>Shown on one row only: Apps when there is one, else the installed games.</summary>
    [ObservableProperty] public partial bool CanAdd { get; set; }
    /// <summary>The cloud games you've played (couch mode shows the whole cloud library in its own row instead); not the
    /// preview's rows ("New in Xbox Cloud Gaming", genres), which it shows like any other.</summary>
    public bool IsCloud => Kind == GameSourceKind.XboxCloud && Title == "Xbox Cloud Gaming";
    public ObservableCollection<HomeTileViewModel> Tiles { get; } = [];
}

/// <summary>A source filter chip ("All", "Installed", "Xbox", "Cloud", "PC", "PlayStation").</summary>
public sealed partial class HomeFilterViewModel(string title, GameSourceKind? kind) : ObservableObject
{
    public string Title { get; } = title;
    public GameSourceKind? Kind { get; } = kind;
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>
/// Home: every game you can play, whichever device it's on (installed on this computer, Xbox consoles, Xbox Cloud,
/// PCs, PlayStations), artwork first. A big banner for what you played last, "Jump back in" across all of them, then a row per
/// device. Setting devices up lives on the Devices page.
/// </summary>
public sealed partial class HomeViewModel : ObservableObject
{
    private const string FavouritesRow = "Favourites";
    private const int JumpCount = 14, HeroCount = 5, RowCount = 60;
    private readonly List<IHomeSource> _sources = [];
    private readonly Dictionary<string, HomeTileViewModel> _tiles = [];
    private readonly HomeHistory _history;
    private readonly DispatcherTimer _heroTimer;
    private bool _rebuildQueued;

    /// <summary>Favourites, collections and chosen pictures.</summary>
    public XStream.Core.Local.GameShelf Shelf { get; }
    public static string ShelfKey(HomeGame g) => XStream.Core.Local.GameShelf.Key(g.Title, g.Key);
    /// <summary>Games owned but not installed (set by the shell): for the Library and search, never Home's rows.</summary>
    public Func<IEnumerable<HomeGame>>? Owned { get; set; }

    public HomeViewModel(StreamViewModel stream, ConsolesViewModel consoles, HomeHistory? history = null, XStream.Core.Local.GameShelf? shelf = null)
    {
        Shelf = shelf ?? new XStream.Core.Local.GameShelf();
        Shelf.Changed += QueueRebuild;
        Stream = stream;
        Consoles = consoles;
        _history = history ?? new HomeHistory();
        consoles.Consoles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasDevices));
        stream.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(StreamViewModel.IsBrowsing) or nameof(StreamViewModel.IsRunning))
            {
                OnPropertyChanged(nameof(ShowHeroPlay));
            }
        };
        // The banner moves on by itself every few seconds (not while the pointer or focus is on it).
        _heroTimer = new DispatcherTimer(TimeSpan.FromSeconds(9), DispatcherPriority.Background, (_, _) => { if (!HoldHero) StepHero(+1); });
        _heroTimer.Start();
        Filters.Add(new HomeFilterViewModel("All", null) { IsOn = true });
    }

    public StreamViewModel Stream { get; }
    public ConsolesViewModel Consoles { get; }

    /// <summary>Open the Devices page (set up a console, PC or PlayStation).</summary>
    public event Action? DevicesRequested;
    /// <summary>Open the Cloud page (browse the whole cloud library).</summary>
    public event Action? CloudRequested;
    /// <summary>Open "Add an app" (Discord, Spotify, anything on this computer).</summary>
    public event Action? AddAppRequested;

    [RelayCommand] private void AddApp() => AddAppRequested?.Invoke();

    [RelayCommand]
    private void Remove(HomeTileViewModel? t)
    {
        if (t is null) return;
        foreach (var s in _sources.OfType<IRemovableHomeSource>())
            if (s.CanRemove(t.Game)) { s.Remove(t.Game); return; }
    }

    public void AddSource(IHomeSource source)
    {
        _sources.Add(source);
        source.Changed += QueueRebuild;
        QueueRebuild();
    }

    public ObservableCollection<HomeTileViewModel> HeroItems { get; } = [];
    public ObservableCollection<HomeTileViewModel> JumpBackIn { get; } = [];
    public ObservableCollection<HomeRowViewModel> Rows { get; } = [];
    public ObservableCollection<HomeFilterViewModel> Filters { get; } = [];

    public bool HasJumpBackIn => JumpBackIn.Count > 0;
    public bool HasGames => _sources.Any(s => s.Games.Count > 0);
    public bool HasDevices => Consoles.Consoles.Count > 0 || _sources.Any(s => s.Kind is GameSourceKind.Pc or GameSourceKind.PlayStation && s.Games.Count > 0);
    /// <summary>Nothing to show yet: the "set up a device" welcome.</summary>
    public bool IsEmpty => !HasGames && !Consoles.IsLoading && !LoadingGames;
    /// <summary>The first list of games is on its way (the public preview's first fetch): "Loading games…", not the empty card.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty), nameof(ShowLoadingGames))] public partial bool LoadingGames { get; set; }
    public bool ShowLoadingGames => LoadingGames && !HasGames;
    public bool HasFilters => Filters.Count > 2;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNoMatches))] public partial bool Filtering { get; set; }
    public bool HasNoMatches => Filtering && JumpBackIn.Count == 0 && Rows.Count == 0;

    // ---- Banner ------------------------------------------------------------------------------------------------

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHero), nameof(HeroPlayText))] public partial HomeTileViewModel? Hero { get; set; }
    /// <summary>The banner's button: "Play", or "Sign in to play" when the game needs an Xbox account that isn't connected.</summary>
    /// <summary>The banner's button shows unless a stream is running (browsing from the mini player: it switches, after asking).</summary>
    public bool ShowHeroPlay => !Stream.IsRunning || Stream.IsBrowsing;
    public string HeroPlayText => Hero is { } h && NeedsSignIn?.Invoke(h) == true ? "Sign in to play" : "Play";
    /// <summary>The sign-in changed: the banner's button may need different words.</summary>
    public void SignInChanged() => OnPropertyChanged(nameof(HeroPlayText));
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHeroArt))] public partial Bitmap? HeroArt { get; set; }
    public bool HasHero => Hero is not null;
    public bool HasHeroArt => HeroArt is not null;
    public bool HasHeroChoice => HeroItems.Count > 1;
    /// <summary>The pointer or focus is on the banner: it stays put.</summary>
    public bool HoldHero { get; set; }
    private int _heroVersion;

    [RelayCommand] private void ShowHero(HomeTileViewModel? t) => Feature(t);
    [RelayCommand] private void NextHero() => StepHero(+1);
    [RelayCommand] private void PrevHero() => StepHero(-1);
    [RelayCommand] private async Task PlayHero() { if (Hero is { } h && PlayCommand.CanExecute(h)) await PlayCommand.ExecuteAsync(h); }

    private void StepHero(int d)
    {
        if (HeroItems.Count < 2) return;
        int i = Hero is null ? 0 : HeroItems.IndexOf(Hero);
        Feature(HeroItems[((i < 0 ? 0 : i) + d + HeroItems.Count) % HeroItems.Count]);
    }

    public async void Feature(HomeTileViewModel? t)
    {
        if (t == Hero && (t is null || HeroArt is not null)) return;
        if (Hero is not null) Hero.IsFeatured = false;
        Hero = t;
        if (t is null) { HeroArt = null; return; }
        t.IsFeatured = true;
        int v = ++_heroVersion;
        string? path = t.ChosenArt ?? t.Game.HeroPath ?? t.Game.ArtPath;
        if (path is null) { HeroArt = null; return; }
        try
        {
            var bmp = await Task.Run(() => { using var f = File.OpenRead(path); return Bitmap.DecodeToWidth(f, 1600); });
            if (v == _heroVersion) HeroArt = bmp; else bmp.Dispose();
        }
        catch { if (v == _heroVersion) HeroArt = null; }
    }

    // ---- Search and filter -------------------------------------------------------------------------------------

    [ObservableProperty] public partial string Search { get; set; } = "";
    partial void OnSearchChanged(string value) => QueueRebuild();
    [RelayCommand] private void ClearSearch() => Search = "";

    [RelayCommand]
    private void SetFilter(HomeFilterViewModel? f)
    {
        if (f is null) return;
        foreach (var x in Filters) x.IsOn = x == f;
        QueueRebuild();
    }

    private GameSourceKind? Kind => Filters.FirstOrDefault(f => f.IsOn)?.Kind;

    // ---- Playing ------------------------------------------------------------------------------------------------

    /// <summary>A tile pressed: the game's page (every way to play it). Apps just start.</summary>
    [RelayCommand]
    private Task Play(HomeTileViewModel? t)
    {
        if (t is null) return Task.CompletedTask;
        if (ShowDetails is not null && !t.Game.App) { ShowDetails(t); return Task.CompletedTask; }
        return PlayNowAsync(t);
    }

    /// <summary>Set by the shell: opens a game's page.</summary>
    public Action<HomeTileViewModel>? ShowDetails { get; set; }

    /// <summary>Starts it, this way.</summary>
    public async Task PlayNowAsync(HomeTileViewModel t)
    {
        if (Stream.IsRunning && !Stream.IsBrowsing) return;
        // An Xbox or cloud game with no Xbox account connected (the public preview, or what an expired sign-in left):
        // sign in first rather than start a stream that can't connect.
        if (NeedsSignIn?.Invoke(t) == true) { SignInRequested?.Invoke(); return; }
        // Browsing Vexel while a game plays in the mini player: ask before ending it for this one.
        if (Stream.IsRunning)
        {
            if (ConfirmSwitch is null || !await ConfirmSwitch(t.Title)) return;
            if (!await Stream.StopAndWaitAsync()) return;
        }
        _history.Played(t.Key);
        try { await t.Game.Play(); }
        catch (Exception ex)
        {
            Services.StreamLauncher.Trace($"App: Home couldn't start {t.Title}: {ex}");
            Consoles.Say($"Couldn't start {t.Title}: {ex.Message}");
        }
        QueueRebuild();
    }

    // ---- The same game on several devices: one tile, several ways to play ------------------------------------------

    /// <summary>The whole cloud catalogue (set by the shell): games to play from the cloud whether or not you have before.</summary>
    public Func<IEnumerable<HomeGame>>? Catalogue { get; set; }
    /// <summary>The games installed here, for their play time (set by the shell).</summary>
    public Func<IReadOnlyList<XStream.Core.Local.InstalledGame>>? Installed { get; set; }
    private Dictionary<string, XStream.Core.Local.InstalledGame>? _installed;
    public XStream.Core.Local.InstalledGame? InstalledFor(string title)
    {
        _installed ??= (Installed?.Invoke() ?? []).GroupBy(g => GameLibrary.NameKey(g.Title)).ToDictionary(x => x.Key, x => x.First());
        return _installed.GetValueOrDefault(GameLibrary.NameKey(title));
    }

    private static bool InDemo => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal));

    /// <summary>The lists changed.</summary>
    public event Action? Rebuilt;

    /// <summary>Best first: on this computer, a console, a PC, a PlayStation, then the cloud.</summary>
    private static int Rank(HomeGame g) => g.Source switch { GameSourceKind.Local => 0, GameSourceKind.Xbox => 1, GameSourceKind.Pc => 2, GameSourceKind.PlayStation => 3, GameSourceKind.XboxCloud => 4, _ => 5 };

    private IEnumerable<HomeGame> Everything() =>
        _sources.SelectMany(s => s.Games).Concat(Catalogue?.Invoke() ?? []).GroupBy(g => g.Key).Select(x => x.First());

    /// <summary>Every way to play this game: what you used last first, then the best. One per device.</summary>
    public IReadOnlyList<HomeTileViewModel> OptionsFor(HomeTileViewModel tile)
    {
        string key = GameLibrary.NameKey(tile.Title);
        var list = key.Length == 0 ? [tile.Game] : EverythingOwned().Where(g => !g.App && GameLibrary.NameKey(g.Title) == key).ToList();
        if (list.All(g => g.Key != tile.Key)) list.Add(tile.Game);
        return list.GroupBy(g => (g.Source, g.DeviceName)).Select(x => x.First())
            .OrderByDescending(g => _history.LastPlayed(g.Key) ?? DateTimeOffset.MinValue).ThenBy(Rank).Select(Tile).ToList();
    }

    /// <summary>With the ones that would have to be installed first (not those installed already).</summary>
    private IEnumerable<HomeGame> EverythingOwned()
    {
        var here = _sources.Where(s => s.Kind == GameSourceKind.Local).SelectMany(s => s.Games).Select(g => GameLibrary.NameKey(g.Title)).ToHashSet();
        return Everything().Concat((Owned?.Invoke() ?? []).Where(g => !here.Contains(GameLibrary.NameKey(g.Title))));
    }

    /// <summary>When it was last played, whichever way.</summary>
    public DateTimeOffset? WhenAnywhere(HomeGame g)
    {
        _when ??= EverythingOwned().GroupBy(ShelfKey).ToDictionary(x => x.Key, x => x.Max(When));
        return _when.GetValueOrDefault(ShelfKey(g));
    }
    private Dictionary<string, DateTimeOffset?>? _when;

    /// <summary>Every game once, A to Z; those that can be played one way, when given. Ones to install only when asked for.</summary>
    /// <param name="only">Copies of it to count (one store's).</param>
    /// <param name="split">Every copy, not once each.</param>
    public IReadOnlyList<HomeGame> Library(GameSourceKind? kind, bool owned = false, Func<HomeGame, bool>? only = null, bool split = false) =>
        (owned || kind == GameSourceKind.Owned ? EverythingOwned() : Everything()).Where(g => !g.App && (kind is null || g.Source == kind) && only?.Invoke(g) != false).GroupBy(g => split ? g.Key : GameLibrary.NameKey(g.Title) is { Length: > 0 } k ? k : g.Key)
            .Select(x => x.OrderBy(Rank).First()).OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Cloud games you don't have anywhere else.</summary>
    public IReadOnlyList<HomeTileViewModel> CloudOnly(int max)
    {
        var owned = _sources.SelectMany(s => s.Games).Where(g => g.Source != GameSourceKind.XboxCloud).Select(g => GameLibrary.NameKey(g.Title)).ToHashSet();
        return (Catalogue?.Invoke() ?? []).Where(g => !owned.Contains(GameLibrary.NameKey(g.Title))).Take(max).Select(Tile).ToList();
    }

    /// <summary>Set by the shell: "End this stream and play …?" (true: yes).</summary>
    public Func<string, Task<bool>>? ConfirmSwitch { get; set; }

    /// <summary>Set by the shell: this game can't play until an account is connected.</summary>
    public Func<HomeTileViewModel, bool>? NeedsSignIn { get; set; }
    /// <summary>Playing needs a sign-in: the shell opens the phone sign-in.</summary>
    public event Action? SignInRequested;

    [RelayCommand] private void OpenDevices() => DevicesRequested?.Invoke();
    [RelayCommand] private void OpenCloud() => CloudRequested?.Invoke();

    // ---- Building -------------------------------------------------------------------------------------------------

    /// <summary>Build the lists again (the cloud catalogue changed).</summary>
    public void Refresh() => QueueRebuild();

    private void QueueRebuild()
    {
        if (_rebuildQueued) return;
        _rebuildQueued = true;
        Dispatcher.UIThread.Post(() => { _rebuildQueued = false; Rebuild(); }, DispatcherPriority.Background);
    }

    /// <summary>When it was last played: started from Vexel, or what the source knows (Xbox title history).</summary>
    public DateTimeOffset? When(HomeGame g)
    {
        var mine = _history.LastPlayed(g.Key);
        return mine is null ? g.LastPlayed : g.LastPlayed is null || mine > g.LastPlayed ? mine : g.LastPlayed;
    }

    /// <summary>
    /// "Jump back in": games started from Vexel first (newest first), then each source's own most recent in turn,
    /// so a source that knows its dates (Xbox) doesn't crowd out the ones that don't (the cloud).
    /// </summary>
    public static IReadOnlyList<HomeGame> Order(IReadOnlyList<IReadOnlyList<HomeGame>> sources, Func<string, DateTimeOffset?> mine,
        int count)
    {
        var picked = new List<HomeGame>();
        var seen = new HashSet<string>();
        sources = sources.Select(s => (IReadOnlyList<HomeGame>)s.Where(g => !g.App).ToList()).ToList(); // apps aren't games to jump back into
        foreach (var g in sources.SelectMany(s => s).Where(g => mine(g.Key) is not null).OrderByDescending(g => mine(g.Key)))
            if (seen.Add(g.Key)) picked.Add(g);
        var queues = sources.Select(s => new Queue<HomeGame>(s
            .Select((g, i) => (g, i)).OrderBy(x => x.g.LastPlayed is null).ThenByDescending(x => x.g.LastPlayed).ThenBy(x => x.i)
            .Select(x => x.g))).ToList();
        while (picked.Count < count && queues.Any(q => q.Count > 0))
            foreach (var q in queues)
            {
                while (q.Count > 0 && !seen.Add(q.Peek().Key)) q.Dequeue();
                if (q.Count == 0) continue;
                var g = q.Dequeue();
                // Installed but never played isn't "jump back in", nor is a game from the public preview.
                if (g.Preview || (g.LastPlayed is null && g.Source is GameSourceKind.Xbox or GameSourceKind.Local)) continue;
                picked.Add(g);
                if (picked.Count >= count) break;
            }
        return picked.Take(count).ToList();
    }

    /// <summary>
    /// Every device's games whose title matches (Couch mode's search): played most recently first, then by name. Ignores
    /// the Home page's own search and filter.
    /// </summary>
    public IReadOnlyList<HomeTileViewModel> Find(string query, int max = 40)
    {
        string q = query.Trim();
        if (q.Length == 0) return [];
        return EverythingOwned()
            .Where(g => GameLibrary.Matches(g.Title, q))
            .GroupBy(g => g.App ? g.Key : GameLibrary.NameKey(g.Title)).Select(x => x.OrderBy(Rank).First())
            .OrderByDescending(g => _history.LastPlayed(g.Key) ?? g.LastPlayed ?? DateTimeOffset.MinValue)
            .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(max).Select(Tile).ToList();
    }

    /// <summary>Clears the Home page's search and filter (Couch mode shows its rows, which they would narrow).</summary>
    public void ShowEverything()
    {
        Search = "";
        if (Filters.FirstOrDefault(f => f.Kind is null) is { IsOn: false } all) SetFilter(all);
    }

    public HomeTileViewModel Tile(HomeGame g)
    {
        if (!_tiles.TryGetValue(g.Key, out var t)) _tiles[g.Key] = t = new HomeTileViewModel(g, PlayCommand) { RemoveCommand = RemoveCommand };
        else if (!ReferenceEquals(t.Game, g)) t.Game = g.ArtPath is null && g.HeroPath is null ? g with { ArtPath = t.Game.ArtPath, HeroPath = t.Game.HeroPath } : g;
        t.IsFavourite = Shelf.IsFavourite(ShelfKey(g));
        t.Download = DownloadFor(g);
        t.ChosenArt = Shelf.Art(ShelfKey(g));
        t.CanRemove = _sources.OfType<IRemovableHomeSource>().Any(s => s.CanRemove(g));
        t.LoadArt();
        return t;
    }

    /// <summary>Wide pictures of your games that are already on disk (the screensaver): yours first, the cloud's if there are few.</summary>
    public IReadOnlyList<string> Pictures()
    {
        IEnumerable<string> Of(Func<HomeGame, bool> which) => EverythingOwned().Where(g => !g.App && which(g)).Select(g => _tiles.GetValueOrDefault(g.Key)?.Game.HeroPath ?? g.HeroPath)
            .OfType<string>().Where(File.Exists).Distinct().Take(120);
        var mine = Of(g => g.Source != GameSourceKind.XboxCloud).ToList();
        return mine.Count >= 8 ? mine : [.. mine, .. Of(g => g.Source == GameSourceKind.XboxCloud).Except(mine).Take(40)];
    }

    /// <summary>What a store is downloading, by name (set by the shell).</summary>
    public Func<string, DownloadItem?>? Download { get; set; }
    public void ShowDownloads() { foreach (var t in _tiles.Values) t.Download = DownloadFor(t.Game); }
    // Only on the copy that's being downloaded, not the same game on a console or in the cloud.
    private DownloadItem? DownloadFor(HomeGame g) => !g.App && g.Source is (GameSourceKind.Local or GameSourceKind.Owned) ? Download?.Invoke(g.Title) : null;

    private void Rebuild()
    {
        var kind = Kind;
        _when = null;
        _installed = null;
        string q = Search.Trim();
        Filtering = kind is not null || q.Length > 0;
        bool Show(HomeGame g) => (kind is null || g.Source == kind) && GameLibrary.Matches(g.Title, q);

        // Filter chips for the sources that have something.
        foreach (var k in Enum.GetValues<GameSourceKind>())
        {
            bool has = _sources.Any(s => s.Kind == k && s.Games.Count > 0);
            var chip = Filters.FirstOrDefault(f => f.Kind == k);
            if (has && chip is null)
            {
                int at = Filters.Count(f => f.Kind is null || f.Kind < k);
                Filters.Insert(at, new HomeFilterViewModel(Label(k), k));
            }
            else if (!has && chip is not null)
            {
                Filters.Remove(chip);
                if (chip.IsOn) Filters[0].IsOn = true;
            }
        }

        var lists = _sources.OrderBy(s => s.Kind).Select(s => (IReadOnlyList<HomeGame>)s.Games.Where(Show).ToList()).ToList();
        // The same game on several devices is one tile, where it's best played.
        var jump = Order(lists, _history.LastPlayed, JumpCount * 3).DistinctBy(g => GameLibrary.NameKey(g.Title)).Take(JumpCount).ToList();
        var best = _sources.SelectMany(s => s.Games).Where(g => !g.App && !g.Preview).GroupBy(g => GameLibrary.NameKey(g.Title))
            .Where(x => x.Key.Length > 0).ToDictionary(x => x.Key, x => x.OrderBy(Rank).First().Key);
        bool Shown(HomeGame g) => g.App || g.Preview || !best.TryGetValue(GameLibrary.NameKey(g.Title), out var b) || b == g.Key;
        Sync(JumpBackIn, jump.Select(Tile).ToList());

        var heroes = jump.Where(g => g.Ready).Take(HeroCount).Select(Tile).ToList();
        // Nothing played yet (no account connected): the banner shows the public preview's first games instead.
        if (heroes.Count == 0)
            heroes = lists.SelectMany(l => l).Where(g => g.Preview && g.HeroPath is not null).Take(HeroCount).Select(Tile).ToList();
        Sync(HeroItems, heroes);
        if (Hero is null || !HeroItems.Contains(Hero)) Feature(HeroItems.FirstOrDefault());
        else if (HeroArt is null) Feature(Hero);

        // Favourites first, when there are any.
        var rows = new List<HomeRowViewModel>();
        var favourites = kind is null && q.Length == 0 ? Everything().Where(g => !g.App && Shelf.IsFavourite(ShelfKey(g))).GroupBy(ShelfKey).Select(x => x.OrderBy(Rank).First())
            .OrderByDescending(g => When(g) ?? DateTimeOffset.MinValue).Take(RowCount).Select(Tile).ToList() : [];
        if (favourites.Count > 0)
        {
            var row = Rows.FirstOrDefault(r => r.Title == FavouritesRow) ?? new HomeRowViewModel(FavouritesRow, "Icon.Star", GameSourceKind.Local);
            Sync(row.Tiles, favourites);
            rows.Add(row);
        }
        // A row per device: Xbox consoles, the cloud, each PC, each PlayStation (newest played first in each).
        static string RowTitle(HomeGame g) => g.Row ?? g.Source switch
        {
            GameSourceKind.XboxCloud => "Xbox Cloud Gaming",
            GameSourceKind.PlayStation => "PlayStation",
            _ => "On " + g.DeviceName,
        };
        foreach (var group in _sources.OrderBy(s => s.Kind).SelectMany(s => s.Games).Where(g => Show(g) && Shown(g)).GroupBy(g => (g.Source, Title: RowTitle(g))))
        {
            var (rowKind, title) = group.Key;
            var existing = Rows.FirstOrDefault(r => r.Kind == rowKind && r.Title == title)
                ?? new HomeRowViewModel(title, group.First().App ? "Icon.Grid" : Icon(rowKind), rowKind, rowKind == GameSourceKind.Local && !group.First().Key.StartsWith("local:rom:", StringComparison.Ordinal) ? AddAppCommand : null);
            var games = rowKind == GameSourceKind.PlayStation ? group.ToList()
                : group.Select((g, i) => (g, i)).OrderByDescending(x => When(x.g) ?? DateTimeOffset.MinValue).ThenBy(x => x.i).Select(x => x.g).ToList();
            // The same game twice on one device (two store products with one name): show it once.
            var names = new HashSet<string>();
            games = games.Where(g => names.Add(GameLibrary.NameKey(g.Title))).ToList();
            Sync(existing.Tiles, games.Take(RowCount).Select(Tile).ToList());
            if (existing.Tiles.Count > 0) rows.Add(existing);
        }
        Sync(Rows, rows);
        var addOn = rows.LastOrDefault(r => r.AddCommand is not null);
        foreach (var r in rows) r.CanAdd = r == addOn;

        OnPropertyChanged(nameof(HasJumpBackIn));
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(ShowLoadingGames));
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(HasHeroChoice));
        OnPropertyChanged(nameof(HasNoMatches));
        // "+2": how many other devices have it (the cloud counts).
        var ways = Everything().Where(g => !g.App).GroupBy(g => GameLibrary.NameKey(g.Title)).ToDictionary(x => x.Key, x => x.Select(g => (g.Source, g.DeviceName)).Distinct().Count());
        foreach (var t in _tiles.Values)
        {
            t.IsFavourite = Shelf.IsFavourite(ShelfKey(t.Game));
            if (t.ChosenArt != Shelf.Art(ShelfKey(t.Game))) { t.ChosenArt = Shelf.Art(ShelfKey(t.Game)); t.LoadArt(); }
        }
        if (!InDemo) Shelf.Saw(_sources.SelectMany(s => s.Games).Where(g => !g.App && !g.Preview).Select(ShelfKey).Distinct().ToList(), DateTimeOffset.UtcNow);
        foreach (var t in _tiles.Values) t.Extra = t.Game.App ? 0 : Math.Max(0, ways.GetValueOrDefault(GameLibrary.NameKey(t.Title), 1) - 1);
        Rebuilt?.Invoke();
    }

    /// <summary>Makes a collection match a list without clearing it (so the view keeps its scroll and focus).</summary>
    public static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> want)
    {
        for (int i = 0; i < want.Count; i++)
        {
            int at = target.IndexOf(want[i]);
            if (at == i) continue;
            if (at > i) target.Move(at, i);
            else target.Insert(i, want[i]);
        }
        while (target.Count > want.Count) target.RemoveAt(target.Count - 1);
    }

    public static string Label(GameSourceKind k) => k switch
    {
        GameSourceKind.Local => "Installed",
        GameSourceKind.Xbox => "Xbox",
        GameSourceKind.XboxCloud => "Cloud",
        GameSourceKind.Pc => "PC",
        GameSourceKind.PlayStation => "PlayStation",
        GameSourceKind.Owned => "Not installed",
        _ => "",
    };

    public static string Icon(GameSourceKind k) => k switch
    {
        GameSourceKind.XboxCloud => "Icon.Cloud",
        GameSourceKind.Pc => "Icon.Pc",
        GameSourceKind.PlayStation => "Icon.PlayStation",
        GameSourceKind.Local => "Icon.Gamepad",
        GameSourceKind.Owned => "Icon.Download",
        _ => "Icon.Console",
    };

    // ---- Demo ----------------------------------------------------------------------------------------------------

    /// <summary>XSTREAM_DEMO_HOME=1 (testing): sample games from every kind of source, with no network. Without
    /// <paramref name="xbox"/> (XSTREAM_DEMO_ACCOUNTS=signedout): only the PC and PlayStation, as with no Microsoft account.</summary>
    public void Demo(string? artDir = null, bool xbox = true)
    {
        var art = artDir is not null && Directory.Exists(artDir)
            ? Directory.GetFiles(artDir, "*.jpg").Concat(Directory.GetFiles(artDir, "*.png")).OrderBy(f => f).ToArray() : [];
        int n = 0;
        string? A() => art.Length == 0 ? null : art[n++ % art.Length];
        var now = DateTimeOffset.Now;
        HomeGame G(string key, string title, GameSourceKind k, string dev, double? hoursAgo, bool ready = true, string? status = null)
            => new(key, title, k, dev, hoursAgo is { } h ? now.AddHours(-h) : null, A(), null, ready, status, () => Task.CompletedTask);
        if (xbox) AddSource(new FixedSource(GameSourceKind.Xbox,
        [
            G("xbox:1:a", "Forza Horizon 5", GameSourceKind.Xbox, "Living Room", 3),
            G("xbox:1:b", "Halo Infinite", GameSourceKind.Xbox, "Living Room", 30),
            G("xbox:1:c", "Starfield", GameSourceKind.Xbox, "Living Room", 80),
            G("xbox:1:d", "Sea of Thieves", GameSourceKind.Xbox, "Living Room", 200),
            G("xbox:1:e", "Minecraft", GameSourceKind.Xbox, "Living Room", null),
        ]));
        if (xbox) AddSource(new FixedSource(GameSourceKind.XboxCloud,
        [
            G("cloud:a", "Hellblade II", GameSourceKind.XboxCloud, "Cloud", null),
            G("cloud:b", "Grounded", GameSourceKind.XboxCloud, "Cloud", null),
            G("cloud:c", "Hi-Fi Rush", GameSourceKind.XboxCloud, "Cloud", null),
        ]));
        AddSource(new FixedSource(GameSourceKind.Pc,
        [
            G("pc:1:a", "Cyberpunk 2077", GameSourceKind.Pc, "Gaming PC", 12),
            G("pc:1:b", "Baldur's Gate 3", GameSourceKind.Pc, "Gaming PC", 50),
            G("pc:1:c", "Desktop", GameSourceKind.Pc, "Gaming PC", null),
        ]));
        AddSource(new FixedSource(GameSourceKind.PlayStation,
        [
            G("ps:1", "Astro Bot", GameSourceKind.PlayStation, "PS5", 6, status: "In rest mode – will wake"),
        ]));
    }

    /// <summary>
    /// README and launch pictures: sample games with art (title -> file, in order): the first five on the "Living Room"
    /// Xbox, the next three in the cloud, three on a PC and one on a PS5. XSTREAM_DEMO_HOME=art uses made-up games with
    /// drawn art; XSTREAM_DEMO_CATALOG uses real games with art from the public catalogue.
    /// </summary>
    public void DemoOriginal(IReadOnlyDictionary<string, string> art)
    {
        var now = DateTimeOffset.Now;
        var games = art.ToList();
        double?[] played = [3, 30, 80, 200, 300, 20, null, null, 12, 50, null, 6];
        HomeGame G(int i, GameSourceKind k, string dev, string? status = null) =>
            new($"{k}:{games[i].Key}", games[i].Key, k, dev, played[i] is { } h ? now.AddHours(-h) : null, games[i].Value, games[i].Value,
                true, status, () => Task.CompletedTask);
        if (games.Count < 12) return;
        AddSource(new FixedSource(GameSourceKind.Xbox, [.. Enumerable.Range(0, 5).Select(i => G(i, GameSourceKind.Xbox, "Living Room"))]));
        AddSource(new FixedSource(GameSourceKind.XboxCloud, [.. Enumerable.Range(5, 3).Select(i => G(i, GameSourceKind.XboxCloud, "Cloud")), G(0, GameSourceKind.XboxCloud, "Cloud"), G(2, GameSourceKind.XboxCloud, "Cloud")]));
        AddSource(new FixedSource(GameSourceKind.Pc, [.. Enumerable.Range(8, 3).Select(i => G(i, GameSourceKind.Pc, "Gaming PC")), G(0, GameSourceKind.Pc, "Gaming PC"), G(1, GameSourceKind.Pc, "Gaming PC")]));
        AddSource(new FixedSource(GameSourceKind.PlayStation, [G(11, GameSourceKind.PlayStation, "PS5", "In rest mode – will wake")]));
    }

    private sealed class FixedSource(GameSourceKind kind, IReadOnlyList<HomeGame> games) : IHomeSource
    {
        public GameSourceKind Kind => kind;
        public IReadOnlyList<HomeGame> Games => games;
        public event Action? Changed { add { } remove { } }
    }
}
