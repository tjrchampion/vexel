using System.Text.Json;
using System.Text.Json.Nodes;

namespace XStream.Core.Accounts;

/// <summary>Where a service's device sign-in lives: the code and token endpoints, and the app's client id and scopes.</summary>
/// <param name="ClientSecret">Only Google wants one (for its "TVs and limited input devices" clients it isn't secret).</param>
public sealed record DeviceFlowEndpoints(string DeviceUrl, string TokenUrl, string ClientId, string Scope, string? ClientSecret = null);

/// <summary>A code waiting to be approved on a phone or computer.</summary>
/// <param name="UserCode">The short code ("ABCD-EFGH").</param>
/// <param name="VerificationUri">The page to enter it on.</param>
/// <param name="VerificationUriComplete">That page with the code already filled in, when the service gives one (Twitch): the QR code opens it.</param>
public sealed record DeviceAuthorization(string UserCode, string VerificationUri, string? VerificationUriComplete, string DeviceCode,
    int IntervalSec, DateTimeOffset Expires)
{
    /// <summary>What the QR code holds: the page with the code filled in if there is one, else the page.</summary>
    public string QrText => VerificationUriComplete ?? VerificationUri;
}

/// <summary>A sign-in that didn't work: declined on the phone, or the service said no. <see cref="Message"/> is for people.</summary>
public sealed class AccountException(string message, string? code = null) : Exception(message)
{
    /// <summary>The OAuth error code ("access_denied", "invalid_grant"), if there was one.</summary>
    public string? Code { get; } = code;
    /// <summary>The service no longer accepts the saved sign-in (refresh refused): the account is Expired, not broken.</summary>
    public bool IsExpired => Code is "invalid_grant" or "interaction_required" or "invalid_token" or "unauthorized";
}

/// <summary>
/// The OAuth 2.0 device authorization flow (RFC 8628), "sign in with your phone": ask for a code, show it (and a QR
/// code of the page), then poll the token endpoint until it's approved, declined or expires. Microsoft, Twitch and
/// Google all speak it; Twitch puts its error in "message" rather than "error", so both are read.
/// </summary>
public sealed class DeviceFlow(HttpClient http, DeviceFlowEndpoints endpoints, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>Gets a code to show.</summary>
    public async Task<DeviceAuthorization> StartAsync(CancellationToken ct = default)
    {
        var form = new List<(string, string)> { ("client_id", endpoints.ClientId), ("scope", endpoints.Scope) };
        // Twitch names the field "scopes"; the others ignore an extra field, but it's only sent where it's wanted.
        if (endpoints.DeviceUrl.Contains("twitch.tv")) form.Add(("scopes", endpoints.Scope));
        using var res = await http.PostAsync(endpoints.DeviceUrl, Form(form), ct);
        var j = await Json(res, ct);
        if (!res.IsSuccessStatusCode || j["device_code"] is null) throw Failure(j, (int)res.StatusCode, "couldn't get a sign-in code");
        string uri = Str(j, "verification_uri") ?? Str(j, "verification_url") ?? "";
        string? complete = Str(j, "verification_uri_complete");
        // Twitch's page link already carries the code ("…/activate?device-code=ABCD"), so it doubles as the complete one.
        if (complete is null && uri.Contains("device-code=", StringComparison.Ordinal)) complete = uri;
        return new DeviceAuthorization(Str(j, "user_code") ?? "", uri, complete, Str(j, "device_code")!,
            Math.Max(1, Int(j, "interval") ?? 5), DateTimeOffset.UtcNow.AddSeconds(Int(j, "expires_in") ?? 900));
    }

    /// <summary>
    /// Waits until the code is approved and returns the token response (access_token, refresh_token, expires_in…).
    /// Declined: <see cref="AccountException"/> (access_denied). Not approved in time: <see cref="TimeoutException"/>.
    /// </summary>
    public async Task<JsonNode> PollAsync(DeviceAuthorization auth, CancellationToken ct = default)
    {
        int interval = auth.IntervalSec;
        while (DateTimeOffset.UtcNow < auth.Expires)
        {
            await _delay(TimeSpan.FromSeconds(interval), ct);
            var form = new List<(string, string)>
            {
                ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("client_id", endpoints.ClientId), ("device_code", auth.DeviceCode),
            };
            if (endpoints.ClientSecret is { Length: > 0 } secret) form.Add(("client_secret", secret));
            if (endpoints.TokenUrl.Contains("twitch.tv")) form.Add(("scopes", endpoints.Scope));
            using var res = await http.PostAsync(endpoints.TokenUrl, Form(form), ct);
            var j = await Json(res, ct);
            if (res.IsSuccessStatusCode && j["access_token"] is not null) return j;
            switch (ErrorCode(j))
            {
                case "authorization_pending": continue;
                case "slow_down": interval += 5; continue; // RFC 8628 §3.5: wait 5 seconds longer from now on
                case "expired_token": throw new TimeoutException("The code expired before it was approved.");
                case "access_denied": throw new AccountException("The sign-in was declined on the other device.", "access_denied");
                default: throw Failure(j, (int)res.StatusCode, "the sign-in didn't go through");
            }
        }
        throw new TimeoutException("The code expired before it was approved.");
    }

    /// <summary>A new access token from a refresh token (the same token endpoint). Refused: <see cref="AccountException"/> with IsExpired.</summary>
    public async Task<JsonNode> RefreshAsync(string refreshToken, CancellationToken ct = default)
    {
        var form = new List<(string, string)> { ("grant_type", "refresh_token"), ("client_id", endpoints.ClientId), ("refresh_token", refreshToken) };
        if (endpoints.ClientSecret is { Length: > 0 } secret) form.Add(("client_secret", secret));
        using var res = await http.PostAsync(endpoints.TokenUrl, Form(form), ct);
        var j = await Json(res, ct);
        if (res.IsSuccessStatusCode && j["access_token"] is not null) return j;
        var code = ErrorCode(j);
        // Twitch answers a dead refresh token with 400 "Invalid refresh token"; Google and Microsoft with invalid_grant.
        if (code is null or "" && (int)res.StatusCode is 400 or 401) code = "invalid_grant";
        if (code?.Contains("invalid refresh token", StringComparison.OrdinalIgnoreCase) == true) code = "invalid_grant";
        throw new AccountException("The saved sign-in was refused.", code);
    }

    private static string? ErrorCode(JsonNode j) => (Str(j, "error") ?? Str(j, "message"))?.Trim();

    private static AccountException Failure(JsonNode j, int status, string what)
    {
        string? code = ErrorCode(j);
        string? detail = Str(j, "error_description");
        return new AccountException($"Sign-in failed: {what}" + (detail is { Length: > 0 } ? $" ({detail})" : code is { Length: > 0 } ? $" ({code})" : $" (HTTP {status})"), code);
    }

    private static FormUrlEncodedContent Form(IEnumerable<(string k, string v)> kv) =>
        new(kv.Select(x => new KeyValuePair<string, string>(x.k, x.v)));

    internal static async Task<JsonNode> Json(HttpResponseMessage res, CancellationToken ct)
    {
        var text = await res.Content.ReadAsStringAsync(ct);
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text) ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    internal static string? Str(JsonNode j, string name) => j[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int? Int(JsonNode j, string name) => j[name] is JsonValue v
        ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? (int)l : v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null
        : null;
}
