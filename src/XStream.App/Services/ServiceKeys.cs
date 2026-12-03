using XStream.Core.Security;

namespace XStream.App.Services;

/// <summary>
/// Your own keys for optional services (SteamGridDB, RetroAchievements, IGDB), in the system's secret store: never in
/// settings.json, so never in a diagnostics export. Read once, then from memory.
/// </summary>
public static class ServiceKeys
{
    public const string SteamGridDb = "service-steamgriddb", RetroUser = "service-retroachievements-user", RetroKey = "service-retroachievements-key",
        IgdbId = "service-igdb-id", IgdbSecret = "service-igdb-secret";
    private static readonly Dictionary<string, string> Read = [];
    public static event Action? Changed;

    public static string Get(string name)
    {
        lock (Read)
        {
            if (Read.TryGetValue(name, out var v)) return v;
            try { v = SecretStore.Default.Get(name) ?? ""; }
            catch (Exception e) { StreamLauncher.Trace("Keys: " + e.Message); v = ""; }
            return Read[name] = v;
        }
    }

    public static void Set(string name, string value)
    {
        value = value.Trim();
        lock (Read)
        {
            if (Read.TryGetValue(name, out var had) && had == value) return;
            Read[name] = value;
        }
        try { if (value.Length == 0) SecretStore.Default.Delete(name); else SecretStore.Default.Set(name, value); }
        catch (Exception e) { StreamLauncher.Trace("Keys: couldn't keep one: " + e.Message); }
        Changed?.Invoke();
    }
}
