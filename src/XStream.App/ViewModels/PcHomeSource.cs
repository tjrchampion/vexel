using Avalonia.Threading;
using XStream.App.Services;
using XStream.App.ViewModels.Home;
using XStream.Core.Pc;

namespace XStream.App.ViewModels;

/// <summary>
/// Home's PC games: one per app on each paired PC (Desktop, Steam Big Picture, the games added in Sunshine), with the
/// PC's box art (cached in ~/.xstream/pc/art) and when Vexel last streamed it. An offline PC's games stay listed from
/// the last app list it gave, marked not ready. Refreshed at start, when PC setup changes, and after each stream.
/// </summary>
public sealed class PcHomeSource : IHomeSource
{
    private readonly PcService _pcs;
    private readonly StreamViewModel _stream;
    private IReadOnlyList<HomeGame> _games = [];
    private int _refreshing;
    private bool _demo;

    public PcHomeSource(PcService pcs, StreamViewModel stream)
    {
        _pcs = pcs;
        _stream = stream;
        // The running app (and so what's ready) changes with a stream.
        stream.RunningChanged += running => { if (!running) _ = RefreshAsync(); };
    }

    public GameSourceKind Kind => GameSourceKind.Pc;
    public IReadOnlyList<HomeGame> Games => _games;
    public event Action? Changed;

    public static string Key(PcHost h, int appId) => $"pc:{h.Id}:{appId}";

    private void Publish(IReadOnlyList<HomeGame> games)
    {
        void Set() { _games = games; Changed?.Invoke(); }
        if (Dispatcher.UIThread.CheckAccess()) Set(); else Dispatcher.UIThread.Post(Set);
    }

    /// <summary>Ask each paired PC for its apps and state, then publish (twice: at once from the cache, then fresh).</summary>
    public async Task RefreshAsync()
    {
        if (_demo || Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            var hosts = _pcs.Saved().Where(h => h.Paired).ToList();
            var played = _pcs.Played();
            // First from what's known (no waiting on the network), marked as checking.
            Publish(hosts.SelectMany(h => Build(h, _pcs.CachedApps(h), null, played, checking: true)).ToList());
            var fresh = await Task.WhenAll(hosts.Select(async h =>
            {
                var (host, info) = await _pcs.ProbeAsync(h);
                var apps = _pcs.CachedApps(host);
                if (info is not null && host.Paired)
                    try
                    {
                        apps = await _pcs.AppsAsync(host);
                        _pcs.SaveApps(host, apps);
                        foreach (var a in apps) await _pcs.ArtAsync(host, a); // cached after the first time
                    }
                    catch (GameStreamException e) when (e.Status == 401) { host = _pcs.Unpair(host); } // the PC forgot this device
                    catch (Exception) { /* keep the cached list */ }
                return host.Paired ? Build(host, apps, info, played, checking: false) : [];
            }));
            Publish(fresh.SelectMany(g => g).ToList());
        }
        finally { Interlocked.Exchange(ref _refreshing, 0); }
    }

    private List<HomeGame> Build(PcHost h, List<PcApp> apps, PcServerInfo? info, Dictionary<string, DateTimeOffset> played, bool checking)
    {
        string device = h.Name.Length > 0 ? h.Name : h.Address;
        string? running = info is { CurrentGame: not 0 } ? apps.FirstOrDefault(a => a.Id == info.CurrentGame)?.Title ?? "Another app" : null;
        var artDir = Path.Combine(PcIdentity.Folder(), "art");
        return apps.Select(a =>
        {
            string key = Key(h, a.Id);
            var art = Path.Combine(artDir, $"{string.Concat(h.Id.Where(char.IsLetterOrDigit))}-{a.Id}.png");
            bool otherRunning = info is { CurrentGame: not 0 } && info.CurrentGame != a.Id;
            bool ready = info is not null && !otherRunning;
            string? status = checking ? "Checking the PC…" : info is null ? "PC offline" : otherRunning ? $"{running} is running on {device}" : null;
            return new HomeGame(key, a.Title, GameSourceKind.Pc, device, played.TryGetValue(key, out var t) ? t : null,
                File.Exists(art) ? art : null, null, ready || checking, status, () => Play(h, a, device, File.Exists(art) ? art : null));
        }).ToList();
    }

    private Task Play(PcHost h, PcApp app, string device, string? art)
    {
        if (_stream.IsRunning || _demo) return Task.CompletedTask;
        _pcs.RecordPlayed(Key(h, app.Id));
        if (art is not null) _stream.Art = [new GameArt(app.Title, art, "", ""), .. _stream.Art.Where(x => x.Path != art)];
        _stream.StartPc(h.Id, device, app.Id, app.Title);
        return Task.CompletedTask;
    }

    /// <summary>XSTREAM_DEMO_PCS (testing): sample PC games, no network; art paths are null (placeholders).</summary>
    public void Demo()
    {
        _demo = true;
        var now = DateTimeOffset.Now;
        HomeGame G(string host, string device, int id, string title, double hoursAgo, bool ready, string? status) =>
            new($"pc:{host}:{id}", title, GameSourceKind.Pc, device, hoursAgo < 0 ? null : now.AddHours(-hoursAgo), null, null, ready, status, () => Task.CompletedTask);
        Publish(
        [
            G("demo-1", "GAMING-PC", 1, "Desktop", -1, false, "Cyberpunk 2077 is running on GAMING-PC"),
            G("demo-1", "GAMING-PC", 2, "Steam Big Picture", 30, false, "Cyberpunk 2077 is running on GAMING-PC"),
            G("demo-1", "GAMING-PC", 3, "Cyberpunk 2077", 1, true, null),
            G("demo-1", "GAMING-PC", 4, "Baldur's Gate 3", 50, false, "Cyberpunk 2077 is running on GAMING-PC"),
            G("demo-3", "Office", 1, "Desktop", -1, false, "PC offline"),
            G("demo-3", "Office", 5, "Hades II", 120, false, "PC offline"),
        ]);
    }
}
