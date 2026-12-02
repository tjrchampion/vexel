using Avalonia.Threading;
using XStream.App.Services;
using XStream.Core.Local;
using XStream.Core.Native;

namespace XStream.App.ViewModels.Home;

/// <summary>
/// Home's installed games: what's installed on this computer from Steam, Epic, GOG, Heroic and the system's own apps
/// (see <see cref="InstalledGames"/>), in an "Installed on this Mac/PC/Deck" row, and the apps you've added (Discord,
/// Spotify…) in an "Apps" row. Found games you take off Home stay hidden (<see cref="HomeApps"/>). Played on this computer, not
/// streamed: Play hands the game to its store. Scanned fresh every time Vexel starts, whenever you come back to it
/// (having just installed something in a store) and every few minutes after (the stores' files are small); nothing is
/// scanned while a demo shows sample games.
/// </summary>
public sealed class LocalHomeSource : IRemovableHomeSource
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(3);
    private readonly Action<string> _say;
    private readonly DispatcherTimer? _timer;
    private readonly HomeApps _apps;
    private IReadOnlyList<InstalledGame> _found = [];
    private string _signature = "";
    private int _scanning;

    public LocalHomeSource(Action<string> say, HomeApps? apps = null)
    {
        _say = say;
        _apps = apps ?? new HomeApps();
        if (InDemo) return;
        Publish();
        _timer = new DispatcherTimer(Every, DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();
        Refresh();
    }

    /// <summary>A demo's sample games are on show (only taking a picture of the real window, XSTREAM_DEMO_SHOT, still scans).</summary>
    private static bool InDemo => Environment.GetEnvironmentVariables().Keys.Cast<string>()
        .Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal) && k is not ("XSTREAM_DEMO_SHOT" or "XSTREAM_DEMO_SHOT_DELAY"
            or "XSTREAM_DEMO_SIZE" or "XSTREAM_DEMO_SCROLL" or "XSTREAM_DEMO_HOME_SCROLL" or "XSTREAM_DEMO_ADDAPP" or "XSTREAM_DEMO_QUICK" or "XSTREAM_DEMO_BOOST" or "XSTREAM_DEMO_STARTUP"));

    public GameSourceKind Kind => GameSourceKind.Local;
    public IReadOnlyList<HomeGame> Games { get; private set; } = [];
    public event Action? Changed;
    /// <summary>Games that weren't there at the last look.</summary>
    public event Action<IReadOnlyList<InstalledGame>>? NewGames;

    /// <summary>"This Mac", "This Deck", "This PC".</summary>
    public static string DeviceName =>
        OperatingSystem.IsMacOS() ? "This Mac" : SteamDeck.IsDeckOrGameMode ? "This Deck" : "This PC";

    /// <summary>Scans again in the background; Home only hears about it when the list changed.</summary>
    public void Refresh()
    {
        if (InDemo || Interlocked.Exchange(ref _scanning, 1) == 1) return;
        Task.Run(() =>
        {
            try
            {
                var found = InstalledGames.Scan(log: StreamLauncher.Trace);
                var fresh = _signature.Length > 0 ? found.Where(g => _found.All(f => f.Id != g.Id)).ToList() : [];
                int added = fresh.Count;
                if (_signature.Length > 0 && added > 0) StreamLauncher.Trace($"Local games: {added} newly installed");
                var sig = string.Join('\n', found.Select(g => $"{g.Id}|{g.Title}|{g.ArtPath}|{g.HeroPath}|{g.LastPlayed?.ToUnixTimeSeconds()}|{g.Playtime?.TotalMinutes}"));
                Dispatcher.UIThread.Post(() =>
                {
                    if (sig == _signature) return;
                    _signature = sig;
                    _found = found;
                    Publish();
                    if (fresh.Count > 0) NewGames?.Invoke(fresh);
                });
            }
            catch (Exception e) { StreamLauncher.Trace("Local games: scan failed: " + e.Message); }
            finally { Interlocked.Exchange(ref _scanning, 0); }
        });
    }

    /// <summary>The found games you haven't hidden, then the apps you've added.</summary>
    private void Publish()
    {
        var hidden = _apps.Hidden;
        Games = _found.Where(g => !hidden.Contains(g.Id)).Select(g => ToHome(g, null))
            .Concat(_apps.Added.Select(a => ToHome(a, "Apps"))).ToList();
        Changed?.Invoke();
    }

    /// <summary>Every installed game found (hidden ones too: playing one still applies its profile).</summary>
    public IReadOnlyList<InstalledGame> Found => _found;
    /// <summary>The apps you added (Discord, Spotify…).</summary>
    public IReadOnlyList<InstalledGame> AddedApps => _apps.Added;

    /// <summary>Found games that are hidden (to show again).</summary>
    public IReadOnlyList<InstalledGame> HiddenGames => _found.Where(g => _apps.Hidden.Contains(g.Id)).ToList();

    /// <summary>Apps already on Home, by id (the picker marks them).</summary>
    public bool IsAdded(string id) => _apps.Added.Any(a => a.Id == id);

    public void Add(InstalledGame app)
    {
        _apps.Add(app);
        Publish();
    }

    public void Unhide(string id)
    {
        _apps.Unhide(id);
        Publish();
    }

    public bool CanRemove(HomeGame game) => game.Key.StartsWith("local:", StringComparison.Ordinal);

    public void Remove(HomeGame game)
    {
        if (!CanRemove(game)) return;
        _apps.Remove(game.Key["local:".Length..]);
        Publish();
    }

    private HomeGame ToHome(InstalledGame g, string? row)
    {
        string device = DeviceName;
        return new HomeGame("local:" + g.Id, g.Title, GameSourceKind.Local, device, g.LastPlayed, g.ArtPath, g.HeroPath,
            Ready: true, Status: null, Play: () => Play(g), Row: row ?? "Installed on " + device[0].ToString().ToLowerInvariant() + device[1..],
            Detail: row is null ? Detail(g) : "App", App: row is not null);
    }

    /// <summary>"Steam · 12 h played", "Epic Games", "App".</summary>
    public static string Detail(InstalledGame g)
    {
        string store = InstalledGames.StoreName(g.Store);
        if (g.Playtime is not { TotalMinutes: >= 1 } t) return store;
        string played = t.TotalHours >= 1 ? $"{Math.Round(t.TotalHours, t.TotalHours < 10 ? 1 : 0)} h played" : $"{(int)t.TotalMinutes} min played";
        return $"{store} · {played}";
    }

    private Task Play(InstalledGame g)
    {
        StreamLauncher.Trace($"App: starting installed game {g.Id}");
        InstalledGames.Start(g.Launch);
        _say(g.Store is LocalStore.App or LocalStore.Gog ? $"Starting {g.Title}…" : $"Starting {g.Title} with {InstalledGames.StoreName(g.Store)}…");
        return Task.CompletedTask;
    }
}
