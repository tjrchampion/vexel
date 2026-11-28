using System.Text.Json.Nodes;
using XStream.Core.Config;
using XStream.Core.Live;
using XStream.Core.Security;

namespace XStream.Core.Accounts;

/// <summary>
/// The app registrations for Twitch and Google (YouTube). Vexel ships without them (each project registers its own,
/// see docs/ACCOUNTS.md): they come from the environment (XSTREAM_TWITCH_CLIENT_ID, XSTREAM_GOOGLE_CLIENT_ID,
/// XSTREAM_GOOGLE_CLIENT_SECRET), else settings.json, else the constants here. None: "Not set up in this build".
/// </summary>
public static class AccountClients
{
    /// <summary>Built-in registrations for a release build (empty in the source).</summary>
    public const string BuiltInTwitchClientId = "", BuiltInGoogleClientId = "", BuiltInGoogleClientSecret = "";

    public static OAuthClient? Twitch(AppSettings s) =>
        Pick("XSTREAM_TWITCH_CLIENT_ID", s.TwitchClientId, BuiltInTwitchClientId) is { } id ? new OAuthClient(id) : null;

    public static OAuthClient? Google(AppSettings s) =>
        Pick("XSTREAM_GOOGLE_CLIENT_ID", s.GoogleClientId, BuiltInGoogleClientId) is { } id
            ? new OAuthClient(id, Pick("XSTREAM_GOOGLE_CLIENT_SECRET", s.GoogleClientSecret, BuiltInGoogleClientSecret))
            : null;

    private static string? Pick(string env, string? setting, string builtIn) =>
        new[] { Environment.GetEnvironmentVariable(env), setting, builtIn }.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>
/// Twitch, for Go live: sign in with the device flow (scope channel:read:stream_key), then fetch the channel's stream
/// key from Helix (GET /helix/streams/key) so there's nothing to paste. Twitch refresh tokens for public clients are
/// single-use: each refresh saves the new one.
/// </summary>
public sealed class TwitchAccount(HttpClient http, ISecretStore secrets, Func<OAuthClient?> client) : OAuthAccount(http, secrets, client)
{
    public override string Id => "twitch";
    public override string Name => "Twitch";
    public override string Icon => "Icon.Twitch";
    public override string Purpose => "Go live on your channel: Vexel fetches your stream key for you";

    protected override DeviceFlowEndpoints Endpoints(OAuthClient c) =>
        new("https://id.twitch.tv/oauth2/device", "https://id.twitch.tv/oauth2/token", c.ClientId, "channel:read:stream_key");

    protected override async Task<(string Id, string Name)> WhoAsync(string token, OAuthClient c, CancellationToken ct)
    {
        var j = await GetJsonAsync("https://api.twitch.tv/helix/users", token, ct, ("Client-Id", c.ClientId));
        var me = j["data"]?[0] ?? throw new AccountException("Twitch didn't say who signed in.");
        return (DeviceFlow.Str(me, "id") ?? "", DeviceFlow.Str(me, "display_name") ?? DeviceFlow.Str(me, "login") ?? "");
    }

    protected override async Task AfterSignInAsync(SavedAccount a, OAuthClient c, CancellationToken ct)
    {
        string token = a.AccessToken;
        var j = await GetJsonAsync($"https://api.twitch.tv/helix/streams/key?broadcaster_id={Uri.EscapeDataString(a.UserId ?? "")}", token, ct, ("Client-Id", c.ClientId));
        var key = DeviceFlow.Str(j["data"]?[0] ?? new JsonObject(), "stream_key");
        if (string.IsNullOrEmpty(key)) throw new AccountException("Twitch didn't give a stream key for this channel.");
        StreamKeyStore.SaveFor(LiveService.Twitch, key, Secrets);
    }

    protected override void Forget() => StreamKeyStore.SaveFor(LiveService.Twitch, "", Secrets);

    protected override async Task RevokeAsync(SavedAccount saved, OAuthClient c)
    {
        try
        {
            using var _ = await Http.PostAsync("https://id.twitch.tv/oauth2/revoke",
                new FormUrlEncodedContent([new("client_id", c.ClientId), new("token", saved.AccessToken)]));
        }
        catch { }
    }
}

/// <summary>
/// YouTube, for Go live: Google's device flow for TVs and limited-input devices (scope youtube.readonly), then the
/// stream key of the channel's default stream: the stream bound to the persistent broadcast (liveBroadcasts,
/// broadcastType=persistent), else the first of its streams (liveStreams, mine=true).
/// </summary>
public sealed class YouTubeAccount(HttpClient http, ISecretStore secrets, Func<OAuthClient?> client) : OAuthAccount(http, secrets, client)
{
    public override string Id => "youtube";
    public override string Name => "YouTube";
    public override string Icon => "Icon.YouTube";
    public override string Purpose => "Go live on your channel: Vexel fetches your stream key for you";

    protected override DeviceFlowEndpoints Endpoints(OAuthClient c) =>
        new("https://oauth2.googleapis.com/device/code", "https://oauth2.googleapis.com/token", c.ClientId,
            "https://www.googleapis.com/auth/youtube.readonly", c.ClientSecret);

    private const string Api = "https://www.googleapis.com/youtube/v3/";

    protected override async Task<(string Id, string Name)> WhoAsync(string token, OAuthClient c, CancellationToken ct)
    {
        var j = await GetJsonAsync(Api + "channels?part=snippet&mine=true", token, ct);
        var ch = j["items"]?[0] ?? throw new AccountException("This Google account has no YouTube channel.");
        return (DeviceFlow.Str(ch, "id") ?? "", DeviceFlow.Str(ch["snippet"] ?? new JsonObject(), "title") ?? "");
    }

    protected override async Task AfterSignInAsync(SavedAccount a, OAuthClient c, CancellationToken ct)
    {
        string token = a.AccessToken;
        string? bound = null;
        try
        {
            var b = await GetJsonAsync(Api + "liveBroadcasts?part=contentDetails&broadcastType=persistent&mine=true", token, ct);
            bound = DeviceFlow.Str(b["items"]?[0]?["contentDetails"] ?? new JsonObject(), "boundStreamId");
        }
        catch (AccountException ex) when (!ex.IsExpired) { /* not enabled for live yet: the streams list says so below */ }
        var s = await GetJsonAsync(Api + "liveStreams?part=cdn,snippet&mine=true&maxResults=50", token, ct);
        var streams = s["items"]?.AsArray() ?? [];
        var stream = streams.FirstOrDefault(x => bound is not null && DeviceFlow.Str(x!, "id") == bound) ?? streams.FirstOrDefault();
        var key = DeviceFlow.Str(stream?["cdn"]?["ingestionInfo"] ?? new JsonObject(), "streamName");
        if (string.IsNullOrEmpty(key))
            throw new AccountException("No stream key yet: open YouTube Studio once and turn on live streaming (it can take a day to be ready).");
        StreamKeyStore.SaveFor(LiveService.YouTube, key, Secrets);
    }

    protected override void Forget() => StreamKeyStore.SaveFor(LiveService.YouTube, "", Secrets);

    protected override async Task RevokeAsync(SavedAccount saved, OAuthClient c)
    {
        try
        {
            using var _ = await Http.PostAsync("https://oauth2.googleapis.com/revoke",
                new FormUrlEncodedContent([new("token", saved.RefreshToken.Length > 0 ? saved.RefreshToken : saved.AccessToken)]));
        }
        catch { }
    }
}
