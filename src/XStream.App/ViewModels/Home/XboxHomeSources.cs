using Avalonia.Threading;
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

    private async Task LoadArtAsync(string key, CloudGame g)
    {
        var poster = await _cloud.Library.ArtAsync(g);
        var hero = await _cloud.Library.ArtAsync(g, hero: true);
        if (poster is null && hero is null) return;
        _art[key] = (poster, hero);
        Dispatcher.UIThread.Post(Rebuild);
    }
}
