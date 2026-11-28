using Avalonia.Threading;
using XStream.App.ViewModels.Home;
using XStream.Core.PlayStation;

namespace XStream.App.ViewModels;

/// <summary>
/// Everything PlayStation in the launcher, in one place for the shell to wire up: <see cref="Setup"/> is the Devices
/// page's section (find, pair, wake, forget; shown with PlayStationSetupView) and <see cref="Home"/> the Home page's
/// source of tiles (one per console; Play wakes it if needed and streams).
/// </summary>
public sealed class PlayStationViewModel
{
    public PlayStationSetupViewModel Setup { get; } = new();
    public PlayStationHomeSource Home { get; }

    public PlayStationViewModel(StreamViewModel stream)
    {
        Home = new PlayStationHomeSource(Setup, stream);
        // After a stream, playstation.json has the new "last played" time.
        stream.RunningChanged += running => { if (!running) Setup.Reload(); };
        // Consoles already paired: see whether they're on or asleep, for Home (nobody without a PlayStation is asked).
        if (Setup.Store.Consoles.Count > 0) DispatcherTimer.RunOnce(() => { if (!Setup.IsDemo) Setup.SearchCommand.Execute(null); }, TimeSpan.FromSeconds(2));
    }

    /// <summary>XSTREAM_DEMO_PS (testing): sample consoles in setup and on Home, no network.</summary>
    public void Demo(string mode) => Setup.Demo(mode);
}

/// <summary>
/// PlayStations on Home. Remote Play can't start a particular game, so each console is one tile: the game it's
/// running if it says (discovery reports it), else "PS5 Home" / "PS4 Home". A console found but not paired shows
/// as not ready with "Register this console first"; playing it asks the shell to open setup.
/// </summary>
public sealed class PlayStationHomeSource : IHomeSource
{
    private readonly PlayStationSetupViewModel _setup;
    private readonly StreamViewModel _stream;
    private IReadOnlyList<HomeGame> _games = [];

    public GameSourceKind Kind => GameSourceKind.PlayStation;
    public IReadOnlyList<HomeGame> Games => _games;
    public event Action? Changed;
    /// <summary>Play on a console that isn't paired: the shell shows the Devices page (PlayStation setup).</summary>
    public event Action? SetupRequested;

    public PlayStationHomeSource(PlayStationSetupViewModel setup, StreamViewModel stream)
    {
        _setup = setup;
        _stream = stream;
        setup.Changed += Rebuild;
        Rebuild();
    }

    private void Rebuild()
    {
        var store = _setup.Store;
        var list = new List<HomeGame>();
        foreach (var row in _setup.Consoles)
        {
            var paired = store.Find(row.HostId);
            string home = row.Kind == PsConsoleKind.PS5 ? "PS5 Home" : "PS4 Home";
            string title = row.IsOn && row.Playing is { Length: > 0 } p ? p : home;
            bool ready = paired is not null && (row.IsOn || row.IsAsleep);
            string? status = paired is null ? "Register this console first"
                : row.IsAsleep ? "In rest mode · will wake"
                : !row.Seen ? "Not found on this network"
                : null;
            string id = row.HostId, name = row.Name;
            list.Add(new HomeGame($"ps:{id}", title, GameSourceKind.PlayStation, name,
                paired?.LastStreamed is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null,
                ArtPath: null, HeroPath: null, ready, status,
                () =>
                {
                    if (_setup.Store.Find(id) is null) SetupRequested?.Invoke();
                    else if (!_setup.IsDemo) _stream.StartPlayStation(id, name); // the stream wakes it from rest mode first
                    return Task.CompletedTask;
                }));
        }
        _games = list.OrderByDescending(g => g.LastPlayed ?? DateTimeOffset.MinValue).ToList();
        if (Dispatcher.UIThread.CheckAccess()) Changed?.Invoke();
        else Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }
}
