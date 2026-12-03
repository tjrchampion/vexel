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

    /// <summary>Pictures from the web, for games whose store keeps none here (null: off, in Settings).</summary>
    public RemoteArt Art { get; }
    public Func<bool>? ArtOnline { get; set; }
    private IReadOnlyList<RomGame> _roms = [];
    private Dictionary<string, InstalledGame> _romGames = [];
    private InstalledGame? _romPlaying;
    private DateTime _romsAt;
    private string _romsSeen = "";
    /// <summary>The folders of emulated games you've added, and whether to look in the usual ones (set by the shell).</summary>
    public Func<(IReadOnlyList<string> Folders, bool Known)>? RomFolders { get; set; }
    /// <summary>Emulated games, as installed ones (for their play time and achievements).</summary>
    public IReadOnlyCollection<InstalledGame> Roms => _romGames.Values;
    /// <summary>The one started last, with its emulator's folder, so it can be seen running.</summary>
    public InstalledGame? RomPlaying => _romPlaying;
    public Emulators? Emulators { get; private set; }
    /// <summary>The systems you have games for.</summary>
    public IEnumerable<EmulatedSystem> RomSystems => _roms.Select(r => r.System).Distinct();
    private IReadOnlyList<HomeGame> _owned = [];
    private DateTime _ownedAt;
    /// <summary>Owned but perhaps not installed, from the stores' own lists (see <see cref="OwnedGames"/>).</summary>
    public IReadOnlyList<HomeGame> Owned => _owned;
    private Dictionary<string, TimeSpan> _ownedTime = [];
    /// <summary>How long its store says you've played a game that isn't installed now.</summary>
    public TimeSpan OwnedTime(string title) => _ownedTime.GetValueOrDefault(XStream.Core.Xbox.GameLibrary.NameKey(title));

    public LocalHomeSource(Action<string> say, HomeApps? apps = null)
    {
        Art = new RemoteArt(Path.Combine(XStream.Core.Config.AppPaths.Root, "local-art"), steamGridDbKey: () => ServiceKeys.Get(ServiceKeys.SteamGridDb));
        _say = say;
        _apps = apps ?? new HomeApps();
        if (InDemo) return;
        Publish();
        _timer = new DispatcherTimer(Every, DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();
        Refresh();
    }

    /// <summary>A demo's sample games are on show (only taking a picture of the real window, XSTREAM_DEMO_SHOT, still scans).</summary>
    internal static bool InDemo => Environment.GetEnvironmentVariables().Keys.Cast<string>()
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
                // The owned lists change rarely: every half hour, or when something's been installed or taken off.
                if (sig != _signature || DateTime.UtcNow - _ownedAt > TimeSpan.FromMinutes(30))
                {
                    _ownedAt = DateTime.UtcNow;
                    var mine = OwnedGames.Scan(log: StreamLauncher.Trace).Where(o => found.All(f => f.Id != o.Id)).ToList();
                    var owned = mine.Select(ToHome).ToList();
                    var time = mine.Where(o => o.Playtime is not null).GroupBy(o => XStream.Core.Xbox.GameLibrary.NameKey(o.Title)).ToDictionary(x => x.Key, x => x.Max(o => o.Playtime!.Value));
                    Dispatcher.UIThread.Post(() =>
                    {
                        _ownedTime = time;
                        bool same = owned.Count == _owned.Count && owned.Zip(_owned).All(p => p.First.Key == p.Second.Key);
                        if (same) return;
                        _owned = owned;
                        Changed?.Invoke();
                    });
                }
                ScanRoms();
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
            .Concat(_roms.Select(r => (Rom: r, Game: _romGames[RomId(r)])).Where(r => !hidden.Contains(r.Game.Id)).Select(r => ToHome(r.Rom, r.Game)))
            .Concat(_apps.Added.Select(a => ToHome(a, a.AddedGame ? null : "Apps"))).ToList();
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

    private static string IconCache => Path.Combine(XStream.Core.Config.AppPaths.Root, "local-art");
    private async Task<(string? Art, string? Hero)> FindArtOrIcon(InstalledGame g)
    {
        var (art, hero) = await FindArt(g.Title, null);
        return art is null && hero is null && g.AddedGame ? (await Task.Run(() => AppIcons.For(g, IconCache)), null) : (art, hero);
    }

    /// <summary>Games you added by hand.</summary>
    public IEnumerable<InstalledGame> AddedGames => _apps.Added.Where(a => a.AddedGame);
    public bool IsAddedGame(string key) => key.StartsWith("local:", StringComparison.Ordinal) && AddedGames.Any(a => "local:" + a.Id == key);
    public void Rename(string key, string title) { _apps.Rename(key["local:".Length..], title); Publish(); }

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
            Detail: row is null ? Detail(g) : "App", App: row is not null,
            FindArt: g.HeroPath is not null || g.ArtPath is not null && !g.AddedGame ? null : row is null ? () => FindArtOrIcon(g) : () => Task.Run<(string?, string?)>(() => (AppIcons.For(g, IconCache), null)));
    }

    // ---- Emulated games ----

    private static string RomId(RomGame r) => "rom:" + r.Path;

    /// <summary>Looks for emulated games now (a folder was added or taken off).</summary>
    public void RescanRoms() { _romsAt = default; Refresh(); }

    /// <summary>Every fifteen minutes (a folder of thousands takes a moment), in the background.</summary>
    private void ScanRoms()
    {
        if (RomFolders?.Invoke() is not { } want || DateTime.UtcNow - _romsAt < TimeSpan.FromMinutes(15)) return;
        _romsAt = DateTime.UtcNow;
        var roots = want.Folders.Concat(want.Known ? Emulation.KnownRoots() : []).ToList();
        var emulators = new Emulators();
        var roms = roots.Count == 0 ? [] : Emulation.Scan(roots, emulators);
        string seen = string.Join('\n', roms.Select(r => r.Path + "|" + r.Program)) + string.Join(',', emulators.Names);
        if (seen == _romsSeen) return;
        _romsSeen = seen;
        StreamLauncher.Trace($"Emulated games: {roms.Count}; emulators: {string.Join(", ", emulators.Names)}");
        var games = roms.ToDictionary(RomId, r => new InstalledGame(RomId(r), r.Title, LocalStore.Emulator, r.Launch ?? new LocalLaunch(), System: r.System.Name));
        Dispatcher.UIThread.Post(() =>
        {
            Emulators = emulators;
            (_roms, _romGames) = (roms, games);
            Publish();
        });
    }

    private HomeGame ToHome(RomGame r, InstalledGame g) => new("local:" + g.Id, g.Title, GameSourceKind.Local, r.System.Name, null, null, null,
        Ready: r.Launch is not null, Status: r.Launch is null ? "Needs " + Emulators.Suggest(r.System) : null,
        Play: async () =>
        {
            if (BeforePlay is { } b) await b(g.Id);
            StreamLauncher.Trace($"App: starting an emulated game with {r.Program}");
            string? dir = r.Launch!.File is { } f && Path.IsPathFullyQualified(f) && Path.GetDirectoryName(f) is { Length: > 8 } d ? d : null;
            _romPlaying = g with { InstallDir = dir };
            InstalledGames.Start(r.Launch);
            _say($"Starting {g.Title} with {r.Program}…");
        },
        Row: r.System.Name, Detail: r.Program is null ? r.System.Name : $"{r.System.Name} · {r.Program}",
        FindArt: async () => ArtOnline?.Invoke() == false ? default : (await Art.FetchAsync(Emulation.ArtUrls(r)), null));

    private HomeGame ToHome(OwnedGame g)
    {
        string store = InstalledGames.StoreName(g.Store);
        return new HomeGame("owned:" + g.Id, g.Title, GameSourceKind.Owned, store, g.LastPlayed, g.ArtPath, g.HeroPath, Ready: true, Status: null,
            Play: () =>
            {
                StreamLauncher.Trace($"App: installing {g.Id}");
                InstalledGames.Start(g.Install);
                _say($"Opening {store} to install {g.Title}…");
                Installing?.Invoke();
                return Task.CompletedTask;
            },
            Detail: store, FindArt: g.ArtPath is null && g.HeroPath is null ? () => FindArt(g.Title, g.ArtUrls) : null);
    }

    private async Task<(string? Art, string? Hero)> FindArt(string title, IReadOnlyList<string>? urls)
    {
        if (ArtOnline?.Invoke() == false) return default;
        string? p = urls is { Count: > 0 } ? await Art.FetchAsync(urls) : null;
        return (null, p ?? await Art.ByNameAsync(title));
    }

    /// <summary>"Steam · 12 h played", "Epic Games", "App".</summary>
    public static string Detail(InstalledGame g)
    {
        string store = InstalledGames.StoreName(g.Store);
        if (g.Playtime is not { TotalMinutes: >= 1 } t) return store;
        string played = t.TotalHours >= 1 ? $"{Math.Round(t.TotalHours, t.TotalHours < 10 ? 1 : 0)} h played" : $"{(int)t.TotalMinutes} min played";
        return $"{store} · {played}";
    }

    /// <summary>A store's been asked to install something.</summary>
    public event Action? Installing;
    public void Say(string text) => _say(text);
    /// <summary>Set by the shell: a game is about to start (its controller layout goes on first).</summary>
    public Func<string, Task>? BeforePlay { get; set; }

    private async Task Play(InstalledGame g)
    {
        if (BeforePlay is { } b) await b(g.Id);
        StreamLauncher.Trace($"App: starting installed game {g.Id}");
        InstalledGames.Start(g.Launch);
        _say(g.Store is LocalStore.App or LocalStore.Gog ? $"Starting {g.Title}…" : $"Starting {g.Title} with {InstalledGames.StoreName(g.Store)}…");
    }
}
