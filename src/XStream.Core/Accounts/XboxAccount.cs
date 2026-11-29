using XStream.Core.Config;
using XStream.Core.Xbox;

namespace XStream.Core.Accounts;

/// <summary>
/// The Microsoft account, for Xbox consoles, Xbox Cloud Gaming, friends, messages and achievements: the same
/// device-code sign-in as before (microsoft.com/link), kept by <see cref="TokenStore"/>. When Microsoft refuses the
/// saved sign-in it becomes Expired (Reconnect) instead of signing the whole app out.
/// </summary>
public sealed class XboxAccount : IAccountProvider
{
    private readonly TokenStore _store;
    private readonly XboxAuth _auth;
    private bool _connecting;
    private (AccountState, string?) _last;

    public XboxAccount(TokenStore store, XboxAuth auth)
    {
        _store = store;
        _auth = auth;
        _last = (State, UserName);
        // Tokens are saved on every renewal: only a change people can see is passed on.
        store.Changed += () =>
        {
            var now = (State, UserName);
            if (now == _last) return;
            _last = now;
            Changed?.Invoke();
        };
    }

    public string Id => "xbox";
    public string Name => "Microsoft / Xbox";
    public string Icon => "Icon.Xbox";
    public string Purpose => "Xbox consoles, Xbox Cloud Gaming, friends, messages and achievements";
    public bool CanConnect => true;
    public event Action? Changed;

    public AccountState State => _connecting ? AccountState.Connecting
        : _store.Load() switch { null => AccountState.NotConnected, { Expired: true } => AccountState.Expired, _ => AccountState.Connected };

    public string? UserName => _store.Load()?.Gamertag;

    public async Task ConnectAsync(Action<DeviceAuthorization> showCode, CancellationToken ct = default)
    {
        _connecting = true;
        Raise();
        try
        {
            var prompt = await _auth.StartDeviceCodeAsync(ct);
            string uri = prompt.VerificationUri;
            // microsoft.com/link fills the code in itself when it comes in the link (otc), so the QR code needs no typing.
            string? complete = uri.TrimEnd('/').EndsWith("microsoft.com/link", StringComparison.OrdinalIgnoreCase)
                ? $"{uri.TrimEnd('/')}?otc={Uri.EscapeDataString(prompt.UserCode)}" : null;
            showCode(new DeviceAuthorization(prompt.UserCode, uri, complete, prompt.DeviceCode, prompt.IntervalSec,
                DateTimeOffset.UtcNow.AddSeconds(prompt.ExpiresInSec)));
            var tokens = await _auth.PollDeviceCodeAsync(prompt, ct);
            _store.Save(tokens);
            await _store.GetFreshAsync(ct); // the streaming token: also checks the account can stream
            try { await _store.GetWebTokenAsync(ct); } catch (Exception ex) when (ex is XboxApiException or HttpRequestException) { /* the gamertag can wait */ }
        }
        finally
        {
            _connecting = false;
            Raise();
        }
    }

    /// <summary>You chose Disconnect (not a sign-in that's gone missing or expired): what was fetched with it goes too.</summary>
    public event Action? Disconnected;

    public void Disconnect()
    {
        _store.SignOut();
        Disconnected?.Invoke();
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (State != AccountState.Connected) return;
        // The web token renews the account token if it's due, and brings the gamertag; an expired sign-in is marked by the store.
        try { await _store.GetWebTokenAsync(ct); }
        catch (SignInExpiredException) { }
        catch (Exception ex) when (ex is XboxApiException or HttpRequestException or TaskCanceledException) { /* offline or a hiccup: still connected */ }
    }

    private void Raise()
    {
        _last = (State, UserName);
        Changed?.Invoke();
    }
}
