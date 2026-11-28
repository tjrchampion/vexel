using System.Net;
using System.Text.Json.Nodes;

namespace XStream.Core.PlayStation;

/// <summary>
/// Pairing Vexel with a console ("registration"). On the console: Settings › System › Remote Play › Link Device
/// (PS5), or Settings › Remote Play Connection Settings › Add Device (PS4), shows an 8-digit PIN for about five
/// minutes. Vexel hands the console's address, the PSN account ID and the PIN to the helper (vexel-ps "register"),
/// which pairs and answers with the keys Vexel saves (<see cref="PsStore"/>) and gives back to it to wake and stream.
/// </summary>
public static class PsRegistration
{
    /// <summary>A PIN as typed (spaces and dashes allowed), or null with why not.</summary>
    public static string? NormalizePin(string? input, out string problem)
    {
        var digits = new string((input ?? "").Where(char.IsAsciiDigit).ToArray());
        problem = digits.Length == 8 ? "" : "The PIN is the 8 digits the console shows under Remote Play.";
        return digits.Length == 8 ? digits : null;
    }

    /// <summary>The "register" command for the helper.</summary>
    public static JsonObject Request(PsFoundConsole console, string accountId, string pin) => PsHelperProtocol.Message("register",
        ("host", console.Address.ToString()), ("console", PsHelperProtocol.ConsoleField(console.Kind)),
        ("account_id", PsHelperProtocol.AccountField(accountId) ?? throw new PsException("That PSN account ID isn't valid.")), ("pin", pin));

    private static string Str(JsonObject m, string key) => m[key] is JsonValue v && v.TryGetValue(out string? s) ? s : "";

    private static bool IsHex(string s, int bytes) => s.Length == bytes * 2 && s.All(Uri.IsHexDigit);

    /// <summary>The paired console from the helper's "registered" event (throws if something needed is missing).</summary>
    public static PsRegisteredConsole FromRegistered(JsonObject m, PsFoundConsole console)
    {
        string registKey = Str(m, "regist_key").ToLowerInvariant(), rpKey = Str(m, "rp_key").ToLowerInvariant();
        if (!IsHex(registKey, 16) || !IsHex(rpKey, 16)) throw new PsException("The pairing answer was incomplete. Try pairing again.");
        var kind = Str(m, "console") switch { "ps4" => PsConsoleKind.PS4, "ps5" => PsConsoleKind.PS5, _ => console.Kind };
        return new PsRegisteredConsole
        {
            HostId = console.HostId, Kind = kind, Address = console.Address.ToString(),
            Name = Str(m, "nickname") is { Length: > 0 } n ? n : console.Name,
            RegistKey = registKey, RpKey = rpKey,
            RpKeyType = m["rp_key_type"]?.ToString() ?? "",
            Target = (int?)m["target"] ?? 0,
            Mac = Str(m, "mac"),
        };
    }

    /// <summary>
    /// Pair with a console through the helper. <paramref name="log"/> gets progress lines (never the account ID or
    /// keys). <paramref name="helper"/> starts the helper (tests pass a pretend one); it's closed afterwards.
    /// </summary>
    public static async Task<PsRegisteredConsole> RegisterAsync(PsFoundConsole console, string accountId, string pin,
        Action<string>? log = null, Func<PsHelperClient>? helper = null, CancellationToken ct = default)
    {
        var request = Request(console, accountId, pin);
        using var c = helper?.Invoke() ?? PsHelperClient.Start();
        if (log is not null) c.Log += log;
        await c.WaitReadyAsync(ct).ConfigureAwait(false);
        var answer = c.WaitFor(m => PsHelperClient.TypeOf(m) == "registered" || IsError(m, "register"), TimeSpan.FromSeconds(45),
            "The console didn't answer the pairing request. Check it's showing the PIN, and on this network.", ct);
        log?.Invoke($"Pairing with {console.Name}");
        c.Send(request);
        var m = await answer.ConfigureAwait(false);
        if (IsError(m, "register")) throw new PsException(Str(m, "message") is { Length: > 0 } why ? why : "Pairing failed.");
        log?.Invoke("Paired");
        return FromRegistered(m, console);
    }

    internal static bool IsError(JsonObject m, string op) => PsHelperClient.TypeOf(m) == "error" && Str(m, "op") is var o && (o == op || o == "protocol");
}

/// <summary>Waking a paired console from rest mode, through the helper (the wake credential comes from the pairing keys).</summary>
public static class PsRemote
{
    /// <summary>Send the wake (the helper sends it to the console's discovery port). It takes 10-20 s to be ready to stream.</summary>
    public static async Task WakeAsync(IPAddress address, PsRegisteredConsole console, Func<PsHelperClient>? helper = null, CancellationToken ct = default)
    {
        using var c = helper?.Invoke() ?? PsHelperClient.Start();
        await c.WaitReadyAsync(ct).ConfigureAwait(false);
        var answer = c.WaitFor(m => PsHelperClient.TypeOf(m) == "woken" || PsRegistration.IsError(m, "wake"), TimeSpan.FromSeconds(10),
            "The PlayStation helper didn't send the wake.", ct);
        c.Send("wake", ("host", address.ToString()), ("console", PsHelperProtocol.ConsoleField(console.Kind)), ("regist_key", console.RegistKey));
        var m = await answer.ConfigureAwait(false);
        if (PsHelperClient.TypeOf(m) == "error") throw new PsException(m["message"]?.ToString() ?? "Couldn't wake the console.");
    }
}
