using System.Text.Json;
using System.Text.Json.Nodes;
using XStream.Core.Security;

namespace XStream.Core.Accounts;

/// <summary>The app registration for a service: its client id (and, for Google, its not-really-secret client secret).</summary>
public sealed record OAuthClient(string ClientId, string? ClientSecret = null);

/// <summary>A connected account's saved tokens (kept in the secret store, never in settings.json).</summary>
public sealed record SavedAccount(string AccessToken, string RefreshToken, DateTimeOffset AccessExpires,
    string? UserId = null, string? UserName = null, bool Expired = false);

/// <summary>
/// An account signed in with the device flow and kept in the secret store (Twitch, YouTube): connect, quiet renewal
/// of the access token, Expired when the service refuses the refresh token, and Disconnect. A service adds its
/// endpoints, how to find who signed in, and what to fetch afterwards (<see cref="AfterSignInAsync"/>).
/// </summary>
public abstract class OAuthAccount : IAccountProvider
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _connecting;

    protected OAuthAccount(HttpClient http, ISecretStore secrets, Func<OAuthClient?> client)
    {
        Http = http;
        Secrets = secrets;
        Client = client;
    }

    protected HttpClient Http { get; }
    protected ISecretStore Secrets { get; }
    protected Func<OAuthClient?> Client { get; }
    /// <summary>Waits between polls (tests make it instant).</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Icon { get; }
    public abstract string Purpose { get; }
    public bool CanConnect => Client() is not null;
    public event Action? Changed;

    protected abstract DeviceFlowEndpoints Endpoints(OAuthClient client);
    /// <summary>Who signed in: (id, display name).</summary>
    protected abstract Task<(string Id, string Name)> WhoAsync(string accessToken, OAuthClient client, CancellationToken ct);
    /// <summary>What to fetch once signed in and on each refresh (the stream key). Throw <see cref="AccountException"/> to report a problem.</summary>
    protected virtual Task AfterSignInAsync(SavedAccount account, OAuthClient client, CancellationToken ct) => Task.CompletedTask;
    /// <summary>What to forget besides the tokens on Disconnect (the stream key).</summary>
    protected virtual void Forget() { }

    private string Key => SecretStore.Account(Id);

    public SavedAccount? Saved
    {
        get
        {
            try { return Secrets.Get(Key) is { } json ? JsonSerializer.Deserialize<SavedAccount>(json) : null; }
            catch (JsonException) { return null; }
        }
    }

    private void Save(SavedAccount? a)
    {
        if (a is null) Secrets.Delete(Key); else Secrets.Set(Key, JsonSerializer.Serialize(a));
        Changed?.Invoke();
    }

    public AccountState State => Client() is null ? AccountState.NotSetUp
        : _connecting ? AccountState.Connecting
        : Saved is not { } s ? AccountState.NotConnected
        : s.Expired ? AccountState.Expired : AccountState.Connected;

    public string? UserName => Saved?.UserName;

    /// <summary>The last problem with something fetched after signing in ("No stream key on this channel"), for the Accounts page.</summary>
    public string? Problem { get; protected set; }

    public async Task ConnectAsync(Action<DeviceAuthorization> showCode, CancellationToken ct = default)
    {
        var client = Client() ?? throw new AccountException($"{Name} isn't set up in this build (no client id: see docs/ACCOUNTS.md).");
        _connecting = true;
        Changed?.Invoke();
        try
        {
            var flow = new DeviceFlow(Http, Endpoints(client), Delay);
            var auth = await flow.StartAsync(ct);
            showCode(auth);
            var tokens = await flow.PollAsync(auth, ct);
            var saved = FromTokens(tokens, null);
            var (id, name) = await WhoAsync(saved.AccessToken, client, ct);
            saved = saved with { UserId = id, UserName = name };
            Save(saved);
            Problem = null;
            try { await AfterSignInAsync(saved, client, ct); }
            catch (AccountException ex) { Problem = ex.Message; }
        }
        finally
        {
            _connecting = false;
            Changed?.Invoke();
        }
    }

    public void Disconnect()
    {
        var saved = Saved;
        var client = Client();
        Forget();
        Problem = null;
        Save(null);
        if (saved is not null && client is not null) _ = RevokeAsync(saved, client); // best effort: the tokens are gone from here anyway
    }

    /// <summary>Tells the service to drop the tokens (optional; failures are ignored).</summary>
    protected virtual Task RevokeAsync(SavedAccount saved, OAuthClient client) => Task.CompletedTask;

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (Client() is not { } client || Saved is not { Expired: false } saved) return;
        try
        {
            var fresh = await FreshAsync(saved, client, ct);
            try { await AfterSignInAsync(fresh, client, ct); Problem = null; }
            catch (AccountException ex) when (!ex.IsExpired) { Problem = ex.Message; }
            Changed?.Invoke();
        }
        catch (AccountException ex) when (ex.IsExpired) { MarkExpired(); }
        catch (HttpRequestException) { /* offline: still connected, try again later */ }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { /* timed out: the same */ }
    }

    /// <summary>A valid access token (renewed first if it's about to run out). Refused: marks the account Expired and throws.</summary>
    public async Task<string> AccessTokenAsync(CancellationToken ct = default)
    {
        var client = Client() ?? throw new AccountException($"{Name} isn't set up in this build.");
        var saved = Saved ?? throw new AccountException($"{Name} isn't connected.");
        if (saved.Expired) throw new AccountException($"{Name} sign-in expired.", "invalid_grant");
        try { return (await FreshAsync(saved, client, ct)).AccessToken; }
        catch (AccountException ex) when (ex.IsExpired) { MarkExpired(); throw; }
    }

    /// <summary>The service said no to the saved sign-in: keep who it was (to say "Reconnect"), drop the tokens.</summary>
    protected void MarkExpired()
    {
        var name = Saved?.UserName;
        Forget();
        Save(new SavedAccount("", "", default, null, name, Expired: true));
    }

    private async Task<SavedAccount> FreshAsync(SavedAccount saved, OAuthClient client, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Saved is { } now && now.AccessToken != saved.AccessToken) saved = now; // renewed meanwhile
            if (saved.AccessExpires > DateTimeOffset.UtcNow.AddMinutes(2)) return saved;
            if (saved.RefreshToken.Length == 0) throw new AccountException("The saved sign-in can't be renewed.", "invalid_grant");
            var tokens = await new DeviceFlow(Http, Endpoints(client)).RefreshAsync(saved.RefreshToken, ct);
            var fresh = FromTokens(tokens, saved);
            Save(fresh);
            return fresh;
        }
        finally { _gate.Release(); }
    }

    private static SavedAccount FromTokens(JsonNode j, SavedAccount? old) => new(
        DeviceFlow.Str(j, "access_token") ?? "",
        // Google doesn't send a new refresh token on refresh; Twitch does (and the old one stops working).
        DeviceFlow.Str(j, "refresh_token") ?? old?.RefreshToken ?? "",
        DateTimeOffset.UtcNow.AddSeconds(DeviceFlow.Int(j, "expires_in") ?? 3600),
        old?.UserId, old?.UserName);

    /// <summary>A GET with a bearer token; 401 means the token's no good (a refresh is due, or the sign-in is gone).</summary>
    protected async Task<JsonNode> GetJsonAsync(string url, string accessToken, CancellationToken ct, params (string Name, string Value)[] headers)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        foreach (var (n, v) in headers) req.Headers.TryAddWithoutValidation(n, v);
        using var res = await Http.SendAsync(req, ct);
        var j = await DeviceFlow.Json(res, ct);
        if ((int)res.StatusCode == 401) throw new AccountException($"{Name} sign-in expired.", "unauthorized");
        if (!res.IsSuccessStatusCode)
            throw new AccountException($"{Name} said no ({(int)res.StatusCode}{(DeviceFlow.Str(j, "message") is { Length: > 0 } m ? ": " + m : "")}).");
        return j;
    }
}
