namespace XStream.Core.Accounts;

/// <summary>Where an account stands.</summary>
public enum AccountState
{
    /// <summary>This build has no app registration for the service (no client id): it can't be connected.</summary>
    NotSetUp,
    NotConnected,
    /// <summary>A sign-in is under way (a code is showing).</summary>
    Connecting,
    Connected,
    /// <summary>It was connected, but the service no longer accepts the saved sign-in: Reconnect.</summary>
    Expired,
}

/// <summary>
/// An account Vexel can connect (Microsoft / Xbox, Twitch, YouTube) or at least report on (Discord). The Accounts page
/// and the first-run step list these; a new service slots in by implementing this. Sign-in is always the device flow
/// ("sign in with your phone": a QR code and a short code), so it works from the couch with a controller.
/// </summary>
public interface IAccountProvider
{
    /// <summary>Stable id ("xbox", "twitch", "youtube", "discord").</summary>
    string Id { get; }
    /// <summary>"Microsoft / Xbox", "Twitch".</summary>
    string Name { get; }
    /// <summary>The icon's resource key ("Icon.Xbox").</summary>
    string Icon { get; }
    /// <summary>One line on what it's for ("Go live with your stream key fetched for you").</summary>
    string Purpose { get; }
    AccountState State { get; }
    /// <summary>Who's connected (gamertag, channel name), when known.</summary>
    string? UserName { get; }
    /// <summary>False for status-only entries (Discord: nothing to sign in to).</summary>
    bool CanConnect { get; }

    /// <summary>
    /// Signs in with the device flow: <paramref name="showCode"/> gets the code to show (on the UI's thread or not, the
    /// caller decides), then this waits until it's approved and finishes setting up. Throws <see cref="AccountException"/>
    /// (declined, refused), <see cref="TimeoutException"/> (code expired) or <see cref="OperationCanceledException"/>.
    /// </summary>
    Task ConnectAsync(Action<DeviceAuthorization> showCode, CancellationToken ct = default);

    /// <summary>Forgets the sign-in on this device (and anything fetched with it).</summary>
    void Disconnect();

    /// <summary>
    /// Checks the saved sign-in, renewing it quietly if it can; marks it Expired only when the service says so (being
    /// offline isn't expiry). Also refreshes what was fetched with it (a stream key, the name).
    /// </summary>
    Task RefreshAsync(CancellationToken ct = default);

    /// <summary>State or name changed (any thread).</summary>
    event Action? Changed;
}

/// <summary>Text for an account's state, shared by the Accounts page, the cards and the sidebar.</summary>
public static class AccountText
{
    /// <summary>"Connected as Tom", "Xbox sign-in expired", "Not connected", "Not set up in this build".</summary>
    public static string Status(IAccountProvider a) => a.State switch
    {
        AccountState.Connected => a.UserName is { Length: > 0 } n ? $"Connected as {n}" : "Connected",
        AccountState.Expired => $"{ShortName(a)} sign-in expired",
        AccountState.Connecting => "Waiting for you to approve…",
        AccountState.NotSetUp => "Not set up in this build",
        _ => "Not connected",
    };

    /// <summary>"Xbox" for "Microsoft / Xbox", else the name.</summary>
    public static string ShortName(IAccountProvider a) => a.Id == "xbox" ? "Xbox" : a.Name;
}
