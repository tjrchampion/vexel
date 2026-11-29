using XStream.Core.Accounts;
using XStream.Core.Config;
using XStream.Core.Xbox;

namespace XStream.App.Services;

/// <summary>The Microsoft account (see <see cref="Account"/>) and everything the launcher asks Xbox for.</summary>
public sealed class XboxService : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly XboxAuth _auth;
    private readonly TokenStore _store;

    public XboxService()
    {
        _auth = new XboxAuth(_http);
        _store = new TokenStore(_auth);
        Account = new XboxAccount(_store, _auth);
        // A new sign-in (or none): the clients made with the old one go.
        Account.Changed += () => { _controlled = null; _social = null; _messaging = null; };
    }

    /// <summary>Connect, Reconnect, Disconnect, and whether it's Connected or Expired (the Accounts page).</summary>
    public XboxAccount Account { get; }

    /// <summary>Connected and not expired: the Xbox parts of Vexel can talk to Xbox.</summary>
    public bool SignedIn => _store.SignedIn;

    /// <summary>
    /// The service turned the sign-in down (401/403) although it hadn't expired as far as we knew: drop the service
    /// tokens so the next call fetches new ones. True if a retry is worth it; false once it's clear the sign-in is gone.
    /// </summary>
    public bool RetryAfterRefused(XboxApiException ex)
    {
        if (ex is SignInExpiredException) return false;
        _store.DropServiceTokens();
        return _store.SignedIn;
    }

    /// <summary>A retry was refused too: say Reconnect (the tokens are dropped, the gamertag kept).</summary>
    public void MarkExpired() => _store.MarkExpired();

    public async Task<IReadOnlyList<XboxConsole>> GetConsolesAsync(AppSettings settings, CancellationToken ct = default)
    {
        var (client, _) = await _store.CreateClientAsync(_http, settings, ct);
        return await client.GetConsolesAsync(ct);
    }

    /// <summary>Recently played console games with their key art.</summary>
    public async Task<IReadOnlyList<LibraryGame>> GetLibraryAsync(AppSettings settings, CancellationToken ct = default)
    {
        var (authz, xuid) = await _store.GetWebTokenAsync(ct);
        return await XboxLibrary.GetRecentAsync(_http, authz, xuid, settings.Locale, ct: ct);
    }

    /// <summary>The signed-in gamertag (Play together's default name), or null if it can't be had right now.</summary>
    public async Task<string?> GamertagAsync(CancellationToken ct = default)
    {
        if (!SignedIn) return null;
        try { await _store.GetWebTokenAsync(ct); } catch { return null; }
        return _auth.Gamertag;
    }

    /// <summary>What this account is running on an Xbox right now (presence).</summary>
    public async Task<(string TitleId, string Name)?> GetNowPlayingAsync(CancellationToken ct = default)
    {
        var (authz, xuid) = await _store.GetWebTokenAsync(ct);
        return await XboxLibrary.GetNowPlayingAsync(_http, authz, xuid, ct);
    }

    public async Task<LibraryGame?> GetTitleAsync(string titleId, AppSettings settings, CancellationToken ct = default)
    {
        var (authz, xuid) = await _store.GetWebTokenAsync(ct);
        return await XboxLibrary.GetTitleAsync(_http, authz, xuid, titleId, settings.Locale, ct);
    }

    /// <summary>
    /// Xbox Cloud Gaming: the offering this account gets (xgpuweb = Game Pass, xgpuwebf2p = free-to-play only),
    /// every title with names and art, and the recently played title ids.
    /// </summary>
    public async Task<(string Offering, IReadOnlyList<CloudGame> Games, IReadOnlyList<string> Recent)> GetCloudLibraryAsync(
        AppSettings settings, CancellationToken ct = default)
    {
        var (client, tokens) = await _store.CreateCloudClientAsync(_http, settings, ct);
        var all = await client.GetCloudTitlesAsync(recent: false, ct);
        IReadOnlyList<CloudTitle> recent = [];
        try { recent = await client.GetCloudTitlesAsync(recent: true, ct); } catch (XboxApiException) { }
        var games = await XboxLibrary.ResolveCloudGamesAsync(_http, all, settings.Locale, ct);
        return (tokens.CloudOffering ?? "xgpuweb", games, recent.Select(r => r.TitleId).ToList());
    }

    /// <summary>Friends, presence and achievements (read-only Xbox Live). A new one after signing out (it keeps the sign-in).</summary>
    public XboxSocial Social => _social ??= new XboxSocial(_http, ct => _store.GetWebTokenAsync(ct));
    private XboxSocial? _social;

    /// <summary>Xbox messages (inbox, conversations, replies). Same sign-in as <see cref="Social"/>.</summary>
    public XboxMessaging Messaging => _messaging ??= new XboxMessaging(_http, ct => _store.GetWebTokenAsync(ct));
    private XboxMessaging? _messaging;

    // ---- Console remote control (power, launching games) -----------------------------------------------
    private XboxConsoleControl? _control;
    private IReadOnlyList<ControlledConsole>? _controlled;
    public XboxConsoleControl Control => _control ??= new XboxConsoleControl(_http, async ct => (await _store.GetWebTokenAsync(ct)).Authorization);

    /// <summary>The console's remote-control id: the same as its stream id, else matched by name.</summary>
    public async Task<string> ControlIdAsync(string serverId, string name, CancellationToken ct = default)
    {
        _controlled ??= await Control.GetConsolesAsync(ct);
        var c = _controlled.FirstOrDefault(x => x.Id.Equals(serverId, StringComparison.OrdinalIgnoreCase))
                ?? _controlled.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (c is null) { _controlled = null; throw new XboxApiException($"{name} doesn't accept remote commands. Turn on remote features on the console.", 404); }
        return c.Id;
    }

    public async Task TurnOffAsync(string serverId, string name, CancellationToken ct = default) =>
        await Control.TurnOffAsync(await ControlIdAsync(serverId, name, ct), ct);

    public async Task RestartAsync(string serverId, string name, CancellationToken ct = default) =>
        await Control.RestartAsync(await ControlIdAsync(serverId, name, ct), ct);

    public async Task LaunchAsync(string serverId, string name, string productId, CancellationToken ct = default) =>
        await Control.LaunchAsync(await ControlIdAsync(serverId, name, ct), productId, ct);

    /// <summary>
    /// "Your games" for a console: what's installed on it that can be started, recently played first, with art
    /// from the title history. Installed games the history doesn't have get their art looked up one by one
    /// (a few at a time; art is a nice-to-have, so a lookup that fails just leaves the tile plain).
    /// </summary>
    public async Task<IReadOnlyList<ConsoleGame>> GetConsoleGamesAsync(string serverId, string name, AppSettings settings, CancellationToken ct = default)
    {
        var installed = await Control.GetInstalledAsync(await ControlIdAsync(serverId, name, ct), ct);
        IReadOnlyList<LibraryGame> recent = [];
        try
        {
            var (authz, xuid) = await _store.GetWebTokenAsync(ct);
            recent = await XboxLibrary.GetRecentAsync(_http, authz, xuid, settings.Locale, max: 60, ct: ct);
        }
        catch (Exception ex) when (ex is XboxApiException or HttpRequestException) { /* no history: names from the console */ }
        var games = ConsoleGames.Merge(installed, recent).ToList();

        using var gate = new SemaphoreSlim(4);
        await Task.WhenAll(games.Select((g, i) => (g, i)).Where(x => x.g.HeroUrl is null && x.g.TitleId.Length > 0).Take(40).Select(async x =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await GetTitleAsync(x.g.TitleId, settings, ct) is { } t) lock (games) games[x.i] = x.g with { HeroUrl = t.HeroUrl };
            }
            catch (Exception ex) when (ex is XboxApiException or HttpRequestException or TaskCanceledException) { }
            finally { gate.Release(); }
        }));
        return games;
    }

    /// <summary>Wakes the console if need be and starts a game on it (see <see cref="XboxConsoleControl.StartGameAsync"/>).</summary>
    public async Task StartGameAsync(string serverId, string name, string productId, CancellationToken ct = default) =>
        await Control.StartGameAsync(await ControlIdAsync(serverId, name, ct), productId, null, ct);

    /// <summary>Downloads a URL's bytes (game art).</summary>
    public Task<byte[]> DownloadAsync(string url, CancellationToken ct) => _http.GetByteArrayAsync(url, ct);

    /// <summary>The games anyone can see in Xbox Cloud Gaming (public catalogue, no sign-in): Home's preview.</summary>
    public Task<IReadOnlyList<XStream.Core.Xbox.CloudGame>> GetPublicCloudGamesAsync(string locale,
        Action<IReadOnlyList<XStream.Core.Xbox.CloudGame>>? partial = null, CancellationToken ct = default) =>
        XStream.Core.Xbox.XboxLibrary.GetPublicCloudGamesAsync(_http, locale, partial, ct);

    public void SignOut() { _controlled = null; _social = null; _messaging = null; Account.Disconnect(); }

    public void Dispose() => _http.Dispose();
}
