using XStream.Core.Accounts;
using XStream.Core.Security;

namespace XStream.App.Services;

/// <summary>
/// Discord on the Accounts page: status only. "Playing … via Vexel" goes through the Discord app's local socket, so
/// there's nothing to sign in to; this says whether Discord is running and who's signed in to it.
/// </summary>
public sealed class DiscordAccount : IAccountProvider
{
    private (bool Running, string? User) _seen;

    public string Id => "discord";
    public string Name => "Discord";
    public string Icon => "Icon.Discord";
    public string Purpose => "\"Playing … via Vexel\" on your profile while you stream (Settings › Launcher)";
    public bool CanConnect => false;
    public AccountState State => _seen.Running ? AccountState.Connected : AccountState.NotConnected;
    public string? UserName => _seen.User;
    public event Action? Changed;

    public Task ConnectAsync(Action<DeviceAuthorization> showCode, CancellationToken ct = default) => Task.CompletedTask;
    public void Disconnect() { }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var now = await DiscordPresence.ProbeAsync();
        if (now == _seen) return;
        _seen = now;
        Changed?.Invoke();
    }
}

/// <summary>
/// Every account Vexel knows, in the order the Accounts page lists them: Microsoft / Xbox, Twitch, YouTube, Discord.
/// One HTTP client for the sign-ins; the client ids for Twitch and Google come from settings or the environment.
/// </summary>
public sealed class AccountsService : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public AccountsService(XboxService xbox, SettingsStore settings)
    {
        Xbox = xbox.Account;
        Twitch = new TwitchAccount(_http, SecretStore.Default, () => AccountClients.Twitch(settings.Current));
        YouTube = new YouTubeAccount(_http, SecretStore.Default, () => AccountClients.Google(settings.Current));
        Discord = new DiscordAccount();
        All = [Xbox, Twitch, YouTube, Discord];
    }

    public XboxAccount Xbox { get; }
    public TwitchAccount Twitch { get; }
    public YouTubeAccount YouTube { get; }
    public DiscordAccount Discord { get; }
    public IReadOnlyList<IAccountProvider> All { get; }

    /// <summary>Where sign-ins are kept ("macOS Keychain").</summary>
    public static string StoreName => SecretStore.Default.Name;

    /// <summary>Quietly renews what can be renewed (at start-up and when the Accounts page opens); never throws.</summary>
    public async Task RefreshAllAsync()
    {
        foreach (var a in All)
            try { await a.RefreshAsync(); }
            catch (Exception ex) { Console.Error.WriteLine($"Accounts: checking {a.Name} failed: {ex.Message}"); }
    }

    public void Dispose() => _http.Dispose();
}
