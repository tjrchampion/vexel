using Avalonia.Threading;
using XStream.App.Services;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels.Home;

/// <summary>Home's Xbox games: what's installed on the consoles whose lists we have, with when you last played them.</summary>
public sealed class XboxHomeSource : IHomeSource
{
    private readonly ConsolesViewModel _consoles;
    private readonly Dictionary<string, string?> _art = [];
    private readonly HashSet<string> _asked = [];

    public XboxHomeSource(ConsolesViewModel consoles)
    {
        _consoles = consoles;
        consoles.InstalledChanged += () => Dispatcher.UIThread.Post(Rebuild);
        consoles.Consoles.CollectionChanged += (_, _) => Rebuild();
        Rebuild();
    }

    public GameSourceKind Kind => GameSourceKind.Xbox;
    public IReadOnlyList<HomeGame> Games { get; private set; } = [];
    public event Action? Changed;

    private void Rebuild()
    {
        var list = new List<HomeGame>();
        foreach (var (c, g) in _consoles.KnownGames())
        {
            string key = $"xbox:{c.ServerId}:{(g.ProductId.Length > 0 ? g.ProductId : g.TitleId)}";
            _art.TryGetValue(key, out var art);
            if (_asked.Add(key)) _ = LoadArtAsync(key, g);
            var console = c;
            var game = g;
            list.Add(new HomeGame(key, g.Name, GameSourceKind.Xbox, c.Name, g.LastPlayed, art, art,
                Ready: true, Status: null, Play: () => _consoles.PlayOnConsoleAsync(console.ServerId, game)));
        }
        Games = list;
        Changed?.Invoke();
    }

    private async Task LoadArtAsync(string key, ConsoleGame g)
    {
        string? path = null;
        try { path = await _consoles.ArtFor(g); } catch { /* placeholder */ }
        if (path is null) return;
        _art[key] = path;
        Dispatcher.UIThread.Post(Rebuild);
    }
}

/// <summary>Home's cloud games: the ones you've played recently in Xbox Cloud Gaming (the Cloud page has the rest).</summary>
public sealed class CloudHomeSource : IHomeSource
{
    private readonly CloudViewModel _cloud;
    private readonly Dictionary<string, (string? Poster, string? Hero)> _art = [];
    private readonly HashSet<string> _asked = [];

    public CloudHomeSource(CloudViewModel cloud)
    {
        _cloud = cloud;
        cloud.Recent.CollectionChanged += (_, _) => Rebuild();
        Rebuild();
    }

    public GameSourceKind Kind => GameSourceKind.XboxCloud;
    public IReadOnlyList<HomeGame> Games { get; private set; } = [];
    public event Action? Changed;

    private void Rebuild()
    {
        var list = new List<HomeGame>();
        foreach (var vm in _cloud.Recent)
        {
            string key = "cloud:" + vm.Game.TitleId;
            _art.TryGetValue(key, out var art);
            if (_asked.Add(key)) _ = LoadArtAsync(key, vm.Game);
            var tile = vm;
            list.Add(new HomeGame(key, vm.Name, GameSourceKind.XboxCloud, "Cloud", null, art.Poster, art.Hero,
                Ready: true, Status: null, Play: () =>
                {
                    if (tile.StreamCommand.CanExecute(tile)) tile.StreamCommand.Execute(tile);
                    return Task.CompletedTask;
                }));
        }
        Games = list;
        Changed?.Invoke();
    }

    /// <summary>The whole catalogue as games (art fetched as each is shown).</summary>
    public IEnumerable<HomeGame> All() => _cloud.All.Select(vm =>
    {
        string key = "cloud:" + vm.Game.TitleId;
        _art.TryGetValue(key, out var art);
        return new HomeGame(key, vm.Name, GameSourceKind.XboxCloud, "Cloud", null, art.Poster, art.Hero, Ready: true, Status: null, Play: () =>
        {
            if (vm.StreamCommand.CanExecute(vm)) vm.StreamCommand.Execute(vm);
            return Task.CompletedTask;
        }, FindArt: async () => (await _cloud.Library.ArtAsync(vm.Game), await _cloud.Library.ArtAsync(vm.Game, hero: true)));
    });

    private async Task LoadArtAsync(string key, CloudGame g)
    {
        var poster = await _cloud.Library.ArtAsync(g);
        var hero = await _cloud.Library.ArtAsync(g, hero: true);
        if (poster is null && hero is null) return;
        _art[key] = (poster, hero);
        Dispatcher.UIThread.Post(Rebuild);
    }
}

/// <summary>
/// Home before an Xbox account is connected: games anyone can see in Xbox Cloud Gaming, from Microsoft's public
/// catalogue (no sign-in, nothing about you), so Home looks like Home instead of an empty page. "New in Xbox Cloud
/// Gaming" (newest releases) and a few genre rows, with the first new games in the banner. Playing one asks you to sign
/// in (see HomeViewModel.NeedsSignIn). Shown only while there's no sign-in and none of your own Xbox or cloud games; the
/// list is cached for a day in ~/.xstream/cloud-catalog.json and its art with the Cloud page's.
/// </summary>
public sealed class PreviewCloudHomeSource : IHomeSource
{
    private static readonly string CacheFile = Path.Combine(XStream.Core.Config.AppPaths.Root, "cloud-catalog.json");
    private readonly XboxService _xbox;
    private readonly CloudLibrary _library;
    private readonly Func<bool> _wanted;
    private readonly Func<string> _locale;
    private IReadOnlyList<CloudGame> _catalog = [];
    private readonly Dictionary<string, (string? Poster, string? Hero)> _art = [];
    private readonly HashSet<string> _asked = [];
    private bool _fetching;

    /// <param name="wanted">Whether to show the preview now (no Xbox sign-in, and none of your own games to show).</param>
    public PreviewCloudHomeSource(XboxService xbox, CloudLibrary library, Func<bool> wanted, Func<string> locale)
    {
        _xbox = xbox;
        _library = library;
        _wanted = wanted;
        _locale = locale;
        _catalog = LoadCache(out _);
    }

    public GameSourceKind Kind => GameSourceKind.XboxCloud;
    public IReadOnlyList<HomeGame> Games { get; private set; } = [];
    public event Action? Changed;
    /// <summary>The list is being fetched for the first time (true) or has something to show / gave up (false). UI thread.</summary>
    public event Action<bool>? LoadingChanged;

    /// <summary>Call when the sign-in or your own games change: shows or hides the preview, fetching the list if it's stale.</summary>
    public void Update()
    {
        if (!_wanted())
        {
            if (Games.Count == 0) return;
            Games = [];
            Changed?.Invoke();
            return;
        }
        _ = LoadCache(out bool fresh);
        if (!fresh) _ = FetchAsync();
        Rebuild();
    }

    private async Task FetchAsync()
    {
        if (_fetching) return;
        _fetching = true;
        if (_catalog.Count == 0) LoadingChanged?.Invoke(true);
        long shownAt = 0;
        try
        {
            // The first time, show games as batches arrive (a cold catalogue takes 10-20 s), at most every second.
            var games = await _xbox.GetPublicCloudGamesAsync(_locale(), partial: soFar =>
            {
                long now = Environment.TickCount64;
                if (soFar.Count == 0 || now - Interlocked.Read(ref shownAt) < 1000) return;
                Interlocked.Exchange(ref shownAt, now);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_catalog.Count >= soFar.Count) return;
                    _catalog = soFar;
                    LoadingChanged?.Invoke(false);
                    Rebuild();
                });
            });
            if (games.Count == 0) return;
            _catalog = games;
            try { await File.WriteAllTextAsync(CacheFile, System.Text.Json.JsonSerializer.Serialize(new Cache(DateTimeOffset.UtcNow, games))); } catch (IOException) { }
            Dispatcher.UIThread.Post(Rebuild);
        }
        catch (Exception ex) { Console.Error.WriteLine($"Home preview: couldn't fetch the cloud catalogue ({ex.Message})"); }
        finally { _fetching = false; Dispatcher.UIThread.Post(() => LoadingChanged?.Invoke(false)); }
    }

    private sealed record Cache(DateTimeOffset Fetched, IReadOnlyList<CloudGame> Games);

    private IReadOnlyList<CloudGame> LoadCache(out bool fresh)
    {
        fresh = false;
        try
        {
            if (!File.Exists(CacheFile)) return _catalog;
            var c = System.Text.Json.JsonSerializer.Deserialize<Cache>(File.ReadAllText(CacheFile));
            if (c?.Games is not { Count: > 0 }) return _catalog;
            fresh = DateTimeOffset.UtcNow - c.Fetched < TimeSpan.FromDays(1);
            if (_catalog.Count == 0) _catalog = c.Games;
            return c.Games;
        }
        catch (Exception) { return _catalog; }
    }

    private void Rebuild()
    {
        if (!_wanted()) { if (Games.Count > 0) { Games = []; Changed?.Invoke(); } return; }
        var list = new List<HomeGame>();
        foreach (var (g, row) in CloudPreview.Arrange(_catalog))
        {
            string key = "preview:" + g.ProductId;
            _art.TryGetValue(key, out var art);
            if (_asked.Add(key)) _ = LoadArtAsync(key, g);
            list.Add(new HomeGame(key, g.Name, GameSourceKind.XboxCloud, "Cloud", null, art.Poster, art.Hero,
                Ready: true, Status: null, Play: () => Task.CompletedTask, Row: row, Preview: true));
        }
        Games = list;
        Changed?.Invoke();
    }

    private async Task LoadArtAsync(string key, CloudGame g)
    {
        var poster = await _library.ArtAsync(g);
        var hero = await _library.ArtAsync(g, hero: true);
        if (poster is null && hero is null) return;
        _art[key] = (poster, hero);
        Dispatcher.UIThread.Post(Rebuild);
    }
}
