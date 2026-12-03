namespace XStream.Core.Market;

/// <summary>
/// Buying in the store's own app instead of the browser. IsThereAnyDeal's link is followed as given (so it's counted, and
/// any tag it adds is kept), and where it ends up is opened in the app, if that store has one and it's installed here.
/// Otherwise the link itself opens in the browser, as before.
/// </summary>
public static class StoreApp
{
    private static readonly HttpClient Http = Make();
    private static HttpClient Make()
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(6) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Vexel)");
        return h;
    }

    /// <summary>The store's page a link leads to (null: it can't be told without a browser).</summary>
    public static async Task<Uri?> ResolveAsync(string url, HttpClient? http = null)
    {
        try
        {
            var at = new Uri(url);
            for (int i = 0; i < 8; i++)
            {
                if (at.Scheme != "https") return null;
                if (Known(at)) return at;
                using var r = await (http ?? Http).GetAsync(at, HttpCompletionOption.ResponseHeadersRead);
                if ((int)r.StatusCode is < 300 or >= 400 || r.Headers.Location is not { } next) return null;
                at = new Uri(at, next);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UriFormatException) { }
        return null;
    }

    private static bool Known(Uri u) => u.Host is "store.steampowered.com" or "store.epicgames.com" or "www.epicgames.com" or "www.gog.com" or "www.microsoft.com" or "apps.microsoft.com" or "www.xbox.com";

    /// <summary>The same page as a link for the store's app; null when it has none. <paramref name="has"/>: is this kind of link answered here? Public for tests.</summary>
    public static string? Link(Uri u, Func<string, bool> has)
    {
        string path = u.AbsolutePath, tail = u.PathAndQuery;
        switch (u.Host)
        {
            case "store.steampowered.com" when path.StartsWith("/app/", StringComparison.Ordinal) || path.StartsWith("/sub/", StringComparison.Ordinal) || path.StartsWith("/bundle/", StringComparison.Ordinal):
                return has("steam") ? "steam://openurl/" + u.AbsoluteUri : null;
            case "store.epicgames.com" or "www.epicgames.com":
                int p = path.IndexOf("/p/", StringComparison.Ordinal);
                // Its app opens /p/<name> pages only.
                return p >= 0 && has("com.epicgames.launcher") ? "com.epicgames.launcher://store" + tail[p..].TrimEnd('/') : null;
            case "www.gog.com" when path.Contains("/game/", StringComparison.Ordinal):
                return has("goggalaxy") ? "goggalaxy://openStoreUrl/" + u.Host + tail : null;
            case "www.microsoft.com" or "apps.microsoft.com" or "www.xbox.com":
                string? id = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => s.ToUpperInvariant()).LastOrDefault(s => s.Length == 12 && s[0] is ('9' or 'B' or 'C') && s.All(char.IsAsciiLetterOrDigit));
                return id is not null && has("ms-windows-store") ? "ms-windows-store://pdp/?ProductId=" + id + (u.Query.Length > 1 ? "&" + u.Query[1..] : "") : null;
        }
        return null;
    }

    /// <summary>Does something on this computer answer links like "steam://"?</summary>
    public static bool Has(string scheme)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(scheme);
                return k?.GetValue("URL Protocol") is not null || scheme == "ms-windows-store";
            }
            if (OperatingSystem.IsMacOS())
            {
                string? app = scheme switch { "steam" => "Steam.app", "com.epicgames.launcher" => "Epic Games Launcher.app", "goggalaxy" => "GOG Galaxy.app", _ => null };
                return app is not null && (Directory.Exists("/Applications/" + app) || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", app)));
            }
            return scheme == "steam" && Steam.SteamShortcuts.SteamRoots().Count > 0;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }
}
