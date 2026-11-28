using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using XStream.Core.Config;

namespace XStream.Core.PlayStation;

/// <summary>
/// The PSN account id a console pairs with: an 8-byte number, sent as base64 of its little-endian bytes (12
/// characters ending in "="). People find it as a long decimal number or already in base64, so both are accepted.
/// </summary>
public static class PsAccountId
{
    public const string Help =
        "Your PSN account ID is a long number tied to your PlayStation account (not your Online ID). " +
        "Paste it as the number or as the 12-character code ending in \"=\". Vexel only uses it to pair with your console; it's saved on this computer and nowhere else.";

    public static string FromNumber(ulong id)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, id);
        return Convert.ToBase64String(b);
    }

    /// <summary>The account id as base64, or null with why not.</summary>
    public static string? Normalize(string? input, out string problem)
    {
        problem = "";
        var s = (input ?? "").Trim();
        if (s.Length == 0) { problem = "Enter your PSN account ID."; return null; }
        if (s.All(char.IsAsciiDigit))
        {
            if (!ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong n) || n == 0)
            { problem = "That number is too long to be an account ID."; return null; }
            return FromNumber(n);
        }
        try
        {
            var bytes = Convert.FromBase64String(s);
            if (bytes.Length == 8) return Convert.ToBase64String(bytes);
        }
        catch (FormatException) { }
        problem = "That doesn't look like an account ID: it's a long number, or 12 characters ending in \"=\".";
        return null;
    }

    public static ulong ToNumber(string base64) => BinaryPrimitives.ReadUInt64LittleEndian(Convert.FromBase64String(base64));
}

/// <summary>
/// What a console gave Vexel when it was paired (all of it needed to wake and stream it). Vexel doesn't look inside the
/// keys: they come from the helper's "registered" event and go back to it unchanged (docs/PS-HELPER-PROTOCOL.md).
/// </summary>
public sealed record PsRegisteredConsole
{
    public required string HostId { get; init; }
    public required string Name { get; init; }
    public PsConsoleKind Kind { get; init; }
    /// <summary>Last address it was seen at (consoles move when the router hands out a new one).</summary>
    public string Address { get; init; } = "";
    /// <summary>The console's registration key, hex (the helper's regist_key): proves who we are when streaming, and wakes it.</summary>
    public required string RegistKey { get; init; }
    /// <summary>The pairing's session key, hex (the helper's rp_key).</summary>
    public required string RpKey { get; init; }
    public string RpKeyType { get; init; } = "";
    /// <summary>The console's Remote Play version from pairing (the helper's target; 0 if unknown).</summary>
    public int Target { get; init; }
    public string Mac { get; init; } = "";
    public DateTime RegisteredAt { get; init; } = DateTime.UtcNow;
    /// <summary>When Vexel last streamed it (Home sorts by this).</summary>
    public DateTime? LastStreamed { get; init; }
}

/// <summary>
/// ~/.xstream/playstation.json: the account id and the paired consoles (their pairing keys are in the secret store). Kept apart from settings.json, which the
/// stream rewrites freely, and never logged.
/// </summary>
public sealed record PsStore
{
    public string? AccountId { get; init; }
    /// <summary>The name shown for this device in the console's list of paired devices, and its device id (made once).</summary>
    public string DeviceId { get; init; } = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
    public List<PsRegisteredConsole> Consoles { get; init; } = [];

    public static string DefaultPath => Path.Combine(AppPaths.Root, "playstation.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// Loads the store. At the usual place the pairing keys live in the secret store (Keychain / Credential Manager /
    /// keyring, <see cref="Security.SecretStore.PlayStation"/>), not in the file; keys still in an older file move there.
    /// An explicit <paramref name="path"/> (tests, tools) keeps everything in that file.
    /// </summary>
    public static PsStore Load(string? path = null)
    {
        PsStore store;
        try
        {
            var p = path ?? DefaultPath;
            store = File.Exists(p) ? JsonSerializer.Deserialize<PsStore>(File.ReadAllText(p), Json) ?? new() : new();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
        if (path is not null) return store;

        bool inFile = store.Consoles.Any(c => c.RegistKey.Length > 0 || c.RpKey.Length > 0);
        var withKeys = store with { Consoles = [.. store.Consoles.Select(c => c.RegistKey.Length > 0 ? c : WithSecretKeys(c))] };
        if (inFile)
            try { withKeys.Save(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
        return withKeys;
    }

    private sealed record Keys(string RegistKey, string RpKey);

    private static PsRegisteredConsole WithSecretKeys(PsRegisteredConsole c)
    {
        try
        {
            if (Security.SecretStore.Default.Get(Security.SecretStore.PlayStation(c.HostId)) is { Length: > 0 } json
                && JsonSerializer.Deserialize<Keys>(json) is { } k)
                return c with { RegistKey = k.RegistKey, RpKey = k.RpKey };
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { }
        return c; // not paired any more as far as Streaming goes: Register again
    }

    public void Save(string? path = null)
    {
        var p = path ?? DefaultPath;
        var toWrite = this;
        if (path is null)
        {
            // Keys to the secret store; the file keeps everything else. Consoles that were forgotten lose theirs.
            var secrets = Security.SecretStore.Default;
            foreach (var c in Consoles.Where(c => c.RegistKey.Length > 0 || c.RpKey.Length > 0))
                secrets.Set(Security.SecretStore.PlayStation(c.HostId), JsonSerializer.Serialize(new Keys(c.RegistKey, c.RpKey)));
            try
            {
                if (File.Exists(p) && JsonSerializer.Deserialize<PsStore>(File.ReadAllText(p), Json) is { } before)
                    foreach (var gone in before.Consoles.Where(b => !Consoles.Any(c => c.HostId.Equals(b.HostId, StringComparison.OrdinalIgnoreCase))))
                        secrets.Delete(Security.SecretStore.PlayStation(gone.HostId));
            }
            catch (JsonException) { }
            toWrite = this with { Consoles = [.. Consoles.Select(c => c with { RegistKey = "", RpKey = "" })] };
        }
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(toWrite, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, p, overwrite: true);
    }

    public PsRegisteredConsole? Find(string idOrAddress) => Consoles.FirstOrDefault(c =>
        c.HostId.Equals(idOrAddress, StringComparison.OrdinalIgnoreCase) || c.Address == idOrAddress
        || c.Name.Equals(idOrAddress, StringComparison.OrdinalIgnoreCase));

    /// <summary>This store with <paramref name="c"/> added (or replacing the same console).</summary>
    public PsStore With(PsRegisteredConsole c) =>
        this with { Consoles = [.. Consoles.Where(x => !x.HostId.Equals(c.HostId, StringComparison.OrdinalIgnoreCase)), c] };

    public PsStore Without(string hostId) =>
        this with { Consoles = [.. Consoles.Where(x => !x.HostId.Equals(hostId, StringComparison.OrdinalIgnoreCase))] };
}
