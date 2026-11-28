using XStream.Core.Pc;

namespace XStream.App.Services;

/// <summary>
/// The launcher's side of PC streaming: the saved PCs, this device's GameStream identity, and one API client per PC
/// (kept, so HTTPS connections are reused). Box art is cached in ~/.xstream/pc/art. All methods are safe off the UI thread.
/// </summary>
public sealed class PcService : IDisposable
{
    private readonly PcHostStore _store = new();
    private readonly Lazy<PcIdentity> _id = new(() => PcIdentity.LoadOrCreate());
    private readonly Dictionary<string, GameStreamClient> _clients = [];
    private readonly object _gate = new();

    public List<PcHost> Saved() => _store.Load();
    public PcHost Save(PcHost h) => _store.Upsert(h);
    /// <summary>The PC forgot this device: drop its pinned certificate (it needs pairing again).</summary>
    public PcHost Unpair(PcHost h)
    {
        lock (_gate) foreach (var k in _clients.Keys.Where(k => k.StartsWith(h.Id + "|")).ToList()) { _clients[k].Dispose(); _clients.Remove(k); }
        return _store.Unpin(h.Id) ?? h with { ServerCertPem = null };
    }

    public void Forget(PcHost h)
    {
        _store.Remove(h.Id);
        lock (_gate) foreach (var k in _clients.Keys.Where(k => k.StartsWith(h.Id + "|")).ToList()) { _clients[k].Dispose(); _clients.Remove(k); }
    }

    private GameStreamClient Client(PcHost h)
    {
        lock (_gate)
        {
            string key = h.Id + "|" + h.Address + "|" + (h.ServerCertPem?.Length ?? 0);
            if (_clients.TryGetValue(key, out var c)) return c;
            c = new GameStreamClient(_id.Value, h.Address, h.HttpPort, h.HttpsPort, h.ServerCertPem);
            _clients[key] = c;
            return c;
        }
    }

    /// <summary>Ask a PC about itself (null: it didn't answer). Updates the saved name / id / ports when it does.</summary>
    public async Task<(PcHost Host, PcServerInfo? Info)> ProbeAsync(PcHost h, CancellationToken ct = default)
    {
        try
        {
            var info = await Client(h).ServerInfoAsync(ct);
            if (info.UniqueId.Length > 0 || info.HostName.Length > 0)
                h = _store.Upsert(h with
                {
                    Id = info.UniqueId.Length > 0 ? info.UniqueId : h.Id,
                    Name = info.HostName.Length > 0 ? info.HostName : h.Name, HttpsPort = info.HttpsPort, Mac = info.Mac,
                });
            return (h, info);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or GameStreamException or IOException or TaskCanceledException)
        {
            return (h, null);
        }
    }

    /// <summary>Pair with the PIN the user types on the PC. The PC's certificate is saved (pinned) on success.</summary>
    public async Task<PcHost> PairAsync(PcHost h, string pin, CancellationToken ct)
    {
        var pem = await Client(h).PairAsync(pin, Environment.MachineName is { Length: > 0 } m ? "Vexel on " + m : "Vexel", wait: TimeSpan.FromMinutes(3), ct: ct);
        return _store.Upsert(h with { ServerCertPem = pem });
    }

    public Task<List<PcApp>> AppsAsync(PcHost h, CancellationToken ct = default) => Client(h).AppListAsync(ct);

    public Task QuitAsync(PcHost h, CancellationToken ct = default) => Client(h).CancelAsync(ct);

    /// <summary>The app's box art as a file (fetched once, then from the cache), or null.</summary>
    public async Task<string?> ArtAsync(PcHost h, PcApp app, CancellationToken ct = default)
    {
        var dir = Path.Combine(PcIdentity.Folder(), "art");
        Directory.CreateDirectory(dir);
        var safe = string.Concat(h.Id.Where(char.IsLetterOrDigit));
        var path = Path.Combine(dir, $"{safe}-{app.Id}.png");
        if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
        try
        {
            var bytes = await Client(h).AppAssetAsync(app.Id, ct);
            if (bytes is null) return null;
            await File.WriteAllBytesAsync(path, bytes, ct);
            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or TaskCanceledException or GameStreamException) { return null; }
    }

    /// <summary>Unpair on both sides: tell the PC to forget this device (best effort), then drop the pinned certificate.</summary>
    public async Task<PcHost> UnpairAsync(PcHost h)
    {
        try { await Client(h).UnpairAsync(); } catch { /* offline: it's forgotten here anyway */ }
        return Unpair(h);
    }

    // ---- Small local records: each PC's app list (Home shows an offline PC's games too) and when Vexel last streamed each app.

    private static readonly System.Text.Json.JsonSerializerOptions Json = new() { WriteIndented = true };
    private static string AppsPath(PcHost h) => Path.Combine(PcIdentity.Folder(), $"apps-{string.Concat(h.Id.Where(char.IsLetterOrDigit))}.json");
    private static string PlayedPath => Path.Combine(PcIdentity.Folder(), "played.json");

    public void SaveApps(PcHost h, List<PcApp> apps)
    {
        try { File.WriteAllText(AppsPath(h), System.Text.Json.JsonSerializer.Serialize(apps, Json)); } catch (IOException) { }
    }

    public List<PcApp> CachedApps(PcHost h)
    {
        try { return File.Exists(AppsPath(h)) ? System.Text.Json.JsonSerializer.Deserialize<List<PcApp>>(File.ReadAllText(AppsPath(h))) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return []; }
    }

    /// <summary>When each app was last streamed from Vexel, by Home key ("pc:&lt;host id&gt;:&lt;app id&gt;").</summary>
    public Dictionary<string, DateTimeOffset> Played()
    {
        lock (_gate)
            try { return File.Exists(PlayedPath) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(PlayedPath)) ?? [] : []; }
            catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return []; }
    }

    public void RecordPlayed(string key)
    {
        lock (_gate)
        {
            var all = Played();
            all[key] = DateTimeOffset.Now;
            try { File.WriteAllText(PlayedPath, System.Text.Json.JsonSerializer.Serialize(all, Json)); } catch (IOException) { }
        }
    }

    public Task<List<DiscoveredPc>> DiscoverAsync(CancellationToken ct = default) => PcDiscovery.BrowseAsync(TimeSpan.FromSeconds(2.5), ct);

    public void Dispose()
    {
        lock (_gate) { foreach (var c in _clients.Values) c.Dispose(); _clients.Clear(); }
    }
}
