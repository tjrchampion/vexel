using System.Text;
using System.Text.Json.Nodes;

namespace XStream.Core.Xbox;

/// <summary>A console as the remote-control service sees it.</summary>
public sealed record ControlledConsole(string Id, string Name, string PowerState, bool RemoteManagementEnabled);

/// <summary>
/// Xbox console remote control (xccs.xboxlive.com, the service the Xbox mobile app uses): power, launching a
/// game, and typing text into the console's keyboard. Needs "Remote features" on the console. Works from
/// anywhere, with or without a stream running. Uses the same xboxlive.com sign-in as the library.
/// Wire format from OpenXbox's xbox-webapi-python (provider/smartglass).
/// </summary>
/// <param name="delay">Waits between checks while a console wakes (tests pass one that doesn't wait).</param>
public sealed class XboxConsoleControl(HttpClient http, Func<CancellationToken, Task<string>> authorization,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private const string Host = "https://xccs.xboxlive.com";
    private readonly string _sessionId = Guid.NewGuid().ToString();

    public async Task<IReadOnlyList<ControlledConsole>> GetConsolesAsync(CancellationToken ct = default)
    {
        using var req = await Request(HttpMethod.Get, "/lists/devices?queryCurrentDevice=false&includeStorageDevices=false", ct);
        return ParseConsoles(await XboxAuth.ReadJson(await http.SendAsync(req, ct), ct));
    }

    public static IReadOnlyList<ControlledConsole> ParseConsoles(JsonNode j) =>
        (j["result"]?.AsArray() ?? []).Where(d => d is not null).Select(d => new ControlledConsole(
            d!["id"]?.GetValue<string>() ?? "", d["name"]?.GetValue<string>() ?? "",
            d["powerState"]?.GetValue<string>() ?? "Unknown", d["remoteManagementEnabled"]?.GetValue<bool>() ?? false)).ToList();

    /// <summary>
    /// What's installed on the console: games, apps and add-ons, with their store product ids. Launching something
    /// that isn't installed only opens its Store page (seen live), so "start this game" offers installed games only.
    /// </summary>
    public async Task<IReadOnlyList<InstalledApp>> GetInstalledAsync(string consoleId, CancellationToken ct = default)
    {
        using var req = await Request(HttpMethod.Get, "/lists/installedApps?deviceId=" + Uri.EscapeDataString(consoleId), ct);
        var j = await XboxAuth.ReadJson(await http.SendAsync(req, ct), ct);
        ThrowIfRefused(j);
        return ParseInstalled(j);
    }

    /// <summary>The installedApps list. Title ids come back as numbers, missing fields as null.</summary>
    public static IReadOnlyList<InstalledApp> ParseInstalled(JsonNode j) =>
        (j["result"]?.AsArray() ?? []).Where(a => a is not null).Select(a => new InstalledApp(
            a!["oneStoreProductId"]?.ToString() ?? "", a["titleId"]?.ToString() ?? "", a["name"]?.ToString() ?? "",
            a["isGame"] is JsonValue g && g.TryGetValue<bool>(out bool isGame) && isGame,
            DateTimeOffset.TryParse(a["lastActiveTime"]?.ToString(), out var last) ? last : null,
            a["parentId"]?.ToString() is { Length: > 0 } parent ? parent : null)).ToList();

    public Task TurnOffAsync(string consoleId, CancellationToken ct = default) => SendAsync(consoleId, "Power", "TurnOff", null, ct);
    public Task RestartAsync(string consoleId, CancellationToken ct = default) => SendAsync(consoleId, "Power", "Reboot", null, ct);
    public Task WakeAsync(string consoleId, CancellationToken ct = default) => SendAsync(consoleId, "Power", "WakeUp", null, ct);

    /// <summary>Start a game or app on the console by its Microsoft Store product id (e.g. 9NBLGGH4R315).</summary>
    public Task LaunchAsync(string consoleId, string productId, CancellationToken ct = default) =>
        SendAsync(consoleId, "Shell", "ActivateApplicationWithOneStoreProductId", new JsonObject { ["oneStoreProductId"] = productId }, ct);

    /// <summary>Type text into whatever text box the console has open (replaces its contents).</summary>
    public Task TypeAsync(string consoleId, string text, CancellationToken ct = default) =>
        SendAsync(consoleId, "Shell", "InjectString", new JsonObject { ["replacementString"] = text }, ct);

    /// <summary>Press a console button (Guide, Menu, View, A, B, X, Y, Up, Down, Left, Right, Nexus).</summary>
    public Task PressAsync(string consoleId, string key, CancellationToken ct = default) =>
        SendAsync(consoleId, "Shell", "InjectKey", new JsonObject { ["keyType"] = key }, ct);

    public static string CommandBody(string sessionId, string consoleId, string type, string command, JsonObject? parameters) =>
        new JsonObject
        {
            ["destination"] = "Xbox", ["type"] = type, ["command"] = command, ["sessionId"] = sessionId,
            ["sourceId"] = "com.microsoft.smartglass", ["parameters"] = new JsonArray(parameters ?? new JsonObject()),
            ["linkedXboxId"] = consoleId,
        }.ToJsonString();

    private async Task SendAsync(string consoleId, string type, string command, JsonObject? parameters, CancellationToken ct)
    {
        JsonNode j;
        try { j = await Post(); }
        catch (XboxApiException ex) when (ex.Status == 401) { _auth = null; j = await Post(); } // token expired: once more, fresh

        async Task<JsonNode> Post()
        {
            using var req = await Request(HttpMethod.Post, "/commands", ct);
            req.Content = new StringContent(CommandBody(_sessionId, consoleId, type, command, parameters), Encoding.UTF8, "application/json");
            return await XboxAuth.ReadJson(await http.SendAsync(req, ct), ct);
        }
        ThrowIfRefused(j);
    }

    /// <summary>The service answers 200 with an error code in "status" when the console says no.</summary>
    private static void ThrowIfRefused(JsonNode j)
    {
        if (j["status"]?["errorCode"]?.GetValue<string>() is not { } code || code == "OK") return;
        throw new ConsoleCommandException(code switch
        {
            "RemoteManagementDisabled" => RemoteOffText,
            "CurrentConsoleNotFound" or "XboxDataNotFound" or "XboxNotFound" => "The console isn't reachable right now.",
            _ => $"The console refused the command ({code}{(j["status"]?["errorMessage"]?.GetValue<string>() is { } m ? ": " + m : "")}).",
        }, code);
    }

    private const string RemoteOffText =
        "Remote features are off on this console. Turn them on in Settings › Devices & connections › Remote features.";

    // ---- Starting a game: check, wake, wait, launch ------------------------------------------------------------
    /// <summary>How long a sleeping console gets to report itself on (the stream's own wake allows about as long).</summary>
    public static readonly TimeSpan WakeTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WakePoll = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LaunchRetry = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Starts a game on the console, waking it first: checks remote features are on and the game is installed
    /// (if the console will say), sends WakeUp and waits until it reports "On", then launches by store product id,
    /// trying a couple more times while a just-woken console finishes starting up. Throws
    /// <see cref="ConsoleCommandException"/> with a plain message (and a code) when it can't.
    /// <paramref name="progress"/> gets short status lines ("Waking Living Room").
    /// </summary>
    public async Task StartGameAsync(string consoleId, string productId, Action<string>? progress = null, CancellationToken ct = default)
    {
        var consoles = await GetConsolesAsync(ct);
        var c = consoles.FirstOrDefault(x => x.Id.Equals(consoleId, StringComparison.OrdinalIgnoreCase))
                ?? throw new ConsoleCommandException("This console doesn't accept remote commands. Turn on remote features on it.", "NotFound");
        if (!c.RemoteManagementEnabled) throw new ConsoleCommandException(RemoteOffText, "RemoteManagementDisabled");

        // Not installed: say so rather than open its Store page. If the console won't list its games, go ahead anyway.
        IReadOnlyList<InstalledApp>? installed = null;
        try { installed = await GetInstalledAsync(c.Id, ct); }
        catch (XboxApiException ex) when (ex is not ConsoleCommandException { Code: "RemoteManagementDisabled" } && ex.Status != 401) { }
        if (installed is { Count: > 0 } && ConsoleGames.Find(installed, productId) is null)
            throw new ConsoleCommandException($"That game isn't installed on {c.Name}.", "NotInstalled");

        if (c.PowerState != "On")
        {
            progress?.Invoke($"Waking {c.Name}");
            await WakeAsync(c.Id, ct);
            bool on = false;
            for (var waited = TimeSpan.Zero; waited < WakeTimeout && !on; waited += WakePoll)
            {
                await Wait(WakePoll, ct);
                on = (await GetConsolesAsync(ct)).Any(x => x.Id == c.Id && x.PowerState == "On");
            }
            if (!on) throw new ConsoleCommandException(
                $"{c.Name} didn't wake up. Set its power mode to Sleep (Settings › General › Power options) so Vexel can wake it.", "WakeTimeout");
        }

        progress?.Invoke("Starting the game");
        for (int attempt = 1; ; attempt++)
        {
            try { await LaunchAsync(c.Id, productId, ct); return; }
            catch (XboxApiException ex) when (attempt < 3 && (ex is ConsoleCommandException { Code: not "RemoteManagementDisabled" } || ex.Status >= 500))
            {
                await Wait(LaunchRetry, ct); // just woken: the console's shell may not take commands for a few seconds
            }
        }
    }

    private Task Wait(TimeSpan t, CancellationToken ct) => delay is null ? Task.Delay(t, ct) : delay(t, ct);

    // The sign-in token, reused for half an hour: getting one takes two round trips, and typing sends a command per burst.
    private (string Value, DateTime At)? _auth;

    private async Task<string> AuthorizationAsync(CancellationToken ct)
    {
        if (_auth is { } a && DateTime.UtcNow - a.At < TimeSpan.FromMinutes(30)) return a.Value;
        var v = await authorization(ct);
        _auth = (v, DateTime.UtcNow);
        return v;
    }

    private async Task<HttpRequestMessage> Request(HttpMethod method, string path, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, Host + path);
        req.Headers.TryAddWithoutValidation("Authorization", await AuthorizationAsync(ct));
        req.Headers.Add("x-xbl-contract-version", "4");
        req.Headers.Add("skillplatform", "RemoteManagement");
        req.Headers.Add("MS-CV", "0.0");
        req.Headers.Add("Accept", "application/json");
        return req;
    }
}

/// <summary>The console (or the remote-control service) said no. <see cref="Code"/> is its error code, or one of
/// Vexel's own: NotFound, NotInstalled, WakeTimeout. The message is plain enough to show as it is.</summary>
public sealed class ConsoleCommandException(string message, string code) : XboxApiException(message, 400)
{
    public string Code { get; } = code;
}
