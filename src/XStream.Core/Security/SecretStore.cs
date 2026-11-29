using System.Security.Cryptography;
using System.Text;
using XStream.Core.Config;

namespace XStream.Core.Security;

/// <summary>
/// Somewhere safe for sign-ins and keys: the macOS Keychain, Windows (DPAPI, tied to your Windows account), or the
/// Linux keyring through secret-tool. Values are short strings (tokens, a stream key, a PEM key). Never logged.
/// </summary>
public interface ISecretStore
{
    /// <summary>Where secrets go, for the Accounts page ("macOS Keychain", "Windows (DPAPI)", "a private file").</summary>
    string Name { get; }

    /// <summary>The value, or null if there's none (or the store can't be read right now).</summary>
    string? Get(string key);

    /// <summary>Saves the value (replacing any old one). Throws if it couldn't be kept anywhere.</summary>
    void Set(string key, string value);

    /// <summary>Removes the value (nothing happens if there's none).</summary>
    void Delete(string key);
}

/// <summary>
/// The one secret store everything uses (<see cref="Default"/>), and the names of what's in it. The first time it's
/// used in a process it moves the old plain files into it (see <see cref="SecretMigration"/>).
/// <para>
/// PlayStation: its account id and registration keys still live in its own file (PsStore, ~/.xstream/playstation.json). To adopt this
/// store, keep them under <see cref="PlayStation"/>(host id) and read the file as a fallback, as <see cref="Pc.PcIdentity"/> does.
/// </para>
/// </summary>
public static class SecretStore
{
    /// <summary>The Microsoft account tokens (was ~/.xstream/tokens.json).</summary>
    public const string XboxTokens = "xbox-tokens";
    /// <summary>The pasted Go live stream key (was ~/.xstream/live-key).</summary>
    public const string LiveKey = "live-key";
    /// <summary>This device's GameStream private key, PEM (was ~/.xstream/pc/client.key; the certificate stays a file).</summary>
    public const string PcClientKey = "pc-client-key";
    /// <summary>A connected account's tokens ("account-twitch").</summary>
    public static string Account(string id) => "account-" + id;
    /// <summary>The stream key fetched from a site's account ("live-key-twitch").</summary>
    public static string LiveKeyFor(string site) => "live-key-" + site;
    /// <summary>Reserved for PlayStation registration keys, one per console (not used yet: see the class notes).</summary>
    public static string PlayStation(string hostId) => "ps-" + hostId;

    private static ISecretStore? _default;
    private static readonly object Gate = new();

    /// <summary>
    /// The store for this device and data folder. Set it (tests) to use another. XSTREAM_SECRETS=file forces the
    /// private-file store, e.g. for a test data folder that must never touch the real Keychain.
    /// </summary>
    public static ISecretStore Default
    {
        get
        {
            lock (Gate)
            {
                if (_default is not null) return _default;
                _default = Create(AppPaths.Root);
                try { SecretMigration.Run(_default, AppPaths.Root); }
                catch (Exception ex) { Console.Error.WriteLine($"Secrets: moving old files failed ({ex.GetType().Name}); they stay where they are"); }
                return _default;
            }
        }
        set { lock (Gate) _default = value; }
    }

    /// <summary>The best store this device has for a data folder, falling back to a private file in it.</summary>
    public static ISecretStore Create(string root)
    {
        var file = new FileSecretStore(Path.Combine(root, "secrets"));
        if (Environment.GetEnvironmentVariable("XSTREAM_SECRETS") is "file") return file;
        string service = ServiceName(root);
        // Mac: "Vexel sign-ins", not "Vexel": 0.7.1's ad-hoc signed builds left items under "Vexel" that builds signed with
        // Vexel's certificate may neither read nor replace without a prompt (see KeychainSecretStore).
        if (OperatingSystem.IsMacOS()) return new LayeredSecretStore(new KeychainSecretStore(service + " sign-ins"), file);
        if (OperatingSystem.IsLinux())
        {
            // SteamOS: the private file first. People sign in in Desktop Mode, where KDE's wallet is open, and play in
            // Game Mode, where it usually isn't running: a sign-in kept in the wallet would vanish there. Saving goes
            // to the file (and clears any wallet copy); reading falls back to the wallet when it's open, so a sign-in
            // an older version saved there is still found and moves to the file on the next save.
            if (IsSteamOS(ReadOsRelease()))
                return SecretToolStore.Usable ? new LayeredSecretStore(file, new SecretToolStore(service)) : file;
            // Other desktops: the keyring only when it's running and unlocked (a locked one would prompt); else the file.
            if (SecretToolStore.Usable) return new LayeredSecretStore(new SecretToolStore(service), file);
        }
        return file; // Windows: the file is DPAPI-protected (see FileSecretStore)
    }

    private static string ReadOsRelease()
    {
        // In a Flatpak, /etc/os-release is the runtime's; the host's (SteamOS on a Deck) is at /run/host/os-release.
        try
        {
            foreach (var f in new[] { "/run/host/os-release", "/etc/os-release" })
                if (File.Exists(f)) return File.ReadAllText(f);
            return "";
        }
        catch (Exception) { return ""; }
    }

    /// <summary>SteamOS (the Steam Deck), from /etc/os-release ("ID=steamos"). Public for tests.</summary>
    public static bool IsSteamOS(string osRelease) =>
        osRelease.Split('\n').Any(l => l.Trim() is "ID=steamos" or "ID=\"steamos\"");

    /// <summary>
    /// The name items get in the system store: "Vexel" for the usual data folder (~/.xstream), with a short tag for
    /// another one (XSTREAM_HOME), so a test data folder never reads or overwrites your real sign-in.
    /// </summary>
    public static string ServiceName(string root)
    {
        string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".xstream");
        if (Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(usual).TrimEnd(Path.DirectorySeparatorChar)) return "Vexel";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root)));
        return "Vexel " + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }
}

/// <summary>
/// A system store with a private-file fallback: reads try the system store first, then the file; a save that the
/// system store refuses (a locked keychain, no keyring daemon on a headless Linux box) goes to the file instead.
/// </summary>
public sealed class LayeredSecretStore(ISecretStore primary, ISecretStore fallback) : ISecretStore
{
    public string Name => primary.Name;
    public ISecretStore Primary => primary;

    public string? Get(string key)
    {
        try { if (primary.Get(key) is { } v) return v; }
        catch (Exception ex) { Note(ex); }
        return fallback.Get(key);
    }

    public void Set(string key, string value)
    {
        try
        {
            primary.Set(key, value);
            fallback.Delete(key); // an older copy in the file would otherwise come back if the system store is lost
        }
        catch (Exception ex)
        {
            Note(ex);
            fallback.Set(key, value);
        }
    }

    public void Delete(string key)
    {
        try { primary.Delete(key); } catch (Exception ex) { Note(ex); }
        fallback.Delete(key);
    }

    private void Note(Exception ex) => Console.Error.WriteLine($"Secrets: {primary.Name} unavailable ({ex.Message}); using {fallback.Name}");
}
