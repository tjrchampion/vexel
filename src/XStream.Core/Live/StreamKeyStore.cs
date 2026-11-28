using XStream.Core.Security;

namespace XStream.Core.Live;

/// <summary>
/// The Go live stream key, kept in the secret store (Keychain, DPAPI, the keyring), never in settings.json, which
/// goes into a diagnostics export. Never logged. Two kinds: the key you paste (one, for whichever site), and the key
/// fetched from a connected Twitch or YouTube account (one per site). Going live uses the site's fetched key when
/// that account is connected, else the pasted one.
/// </summary>
public static class StreamKeyStore
{
    /// <summary>The pasted key ("" for none). With a path (tests, older files): that file instead.</summary>
    public static string Load(string? path = null, ISecretStore? store = null)
    {
        if (path is not null)
            try { return File.Exists(path) ? File.ReadAllText(path).Trim() : ""; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        return (store ?? SecretStore.Default).Get(SecretStore.LiveKey)?.Trim() ?? "";
    }

    /// <summary>The key to go live with on a site: its account's key if one was fetched, else the pasted key.</summary>
    public static string LoadFor(LiveService site, ISecretStore? store = null)
    {
        store ??= SecretStore.Default;
        return Fetched(site, store) is { Length: > 0 } k ? k : Load(store: store);
    }

    /// <summary>The key fetched from the site's connected account, or "".</summary>
    public static string Fetched(LiveService site, ISecretStore? store = null) =>
        site == LiveService.Custom ? "" : (store ?? SecretStore.Default).Get(SecretStore.LiveKeyFor(Site(site)))?.Trim() ?? "";

    /// <summary>Saves the pasted key (an empty one deletes it). With a path: an owner-only file there instead (tests).</summary>
    public static void Save(string key, string? path = null, ISecretStore? store = null)
    {
        key = key.Trim();
        if (path is null)
        {
            store ??= SecretStore.Default;
            if (key.Length == 0) store.Delete(SecretStore.LiveKey); else store.Set(SecretStore.LiveKey, key);
            return;
        }
        if (key.Length == 0) { if (File.Exists(path)) File.Delete(path); return; }
        if (OperatingSystem.IsWindows()) { File.WriteAllText(path, key); return; }
        using var f = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        using var w = new StreamWriter(f);
        w.Write(key);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); // an older file keeps its old mode otherwise
    }

    /// <summary>Saves (or, empty, forgets) the key fetched from a site's account.</summary>
    public static void SaveFor(LiveService site, string key, ISecretStore? store = null)
    {
        if (site == LiveService.Custom) return;
        store ??= SecretStore.Default;
        string name = SecretStore.LiveKeyFor(Site(site));
        if (key.Trim().Length == 0) store.Delete(name); else store.Set(name, key.Trim());
    }

    public static bool HasKey => Load().Length > 0;

    private static string Site(LiveService s) => s == LiveService.YouTube ? "youtube" : "twitch";
}
