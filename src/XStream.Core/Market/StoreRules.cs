namespace XStream.Core.Market;

/// <summary>Which computer the store page is for: what runs there decides which prices are worth showing.</summary>
public enum StorePlatform { Windows, Mac, Linux }

/// <summary>
/// The store page's rules: which shops and prices make sense on this computer, cheapest first, and what to do after
/// buying (Steam can install the game straight away; the other stores' own apps install theirs). Public for tests.
/// </summary>
public static class StoreRules
{
    public static StorePlatform Current =>
        OperatingSystem.IsWindows() ? StorePlatform.Windows : OperatingSystem.IsMacOS() ? StorePlatform.Mac : StorePlatform.Linux;

    /// <summary>The Microsoft Store (Xbox app) only sells Windows games.</summary>
    public static bool IsMicrosoft(string shop) => shop.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shops worth asking about on this computer.</summary>
    public static bool ShopFits(string shop, StorePlatform p) => p == StorePlatform.Windows || !IsMicrosoft(shop);

    /// <summary>
    /// A price worth showing on this computer. Windows: all of them. Mac: games that run on a Mac. Linux and the Deck:
    /// Linux games, and Windows games bought on Steam (Proton plays most of them) or anywhere Heroic reaches (Epic, GOG).
    /// A price that doesn't say what it runs on is shown.
    /// </summary>
    public static bool DealFits(ItadDeal d, StorePlatform p)
    {
        if (!ShopFits(d.Shop.Name, p)) return false;
        if (p == StorePlatform.Windows || d.Platforms is not { Count: > 0 } platforms) return true;
        bool Has(string name) => platforms.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (p == StorePlatform.Mac) return Has("Mac");
        if (Has("Linux")) return true;
        string drm = string.Join(' ', d.Drm?.Select(x => x.Name) ?? []) + " " + d.Shop.Name;
        return drm.Contains("Steam", StringComparison.OrdinalIgnoreCase) || drm.Contains("GOG", StringComparison.OrdinalIgnoreCase)
            || drm.Contains("Epic", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The prices to show for one game, cheapest first (a sale before the same price at full price).</summary>
    public static IReadOnlyList<ItadDeal> Offers(IEnumerable<ItadDeal> deals, StorePlatform p) =>
        deals.Where(d => DealFits(d, p)).OrderBy(d => d.Price.Amount).ThenByDescending(d => d.Cut).ThenBy(d => d.Shop.Name).ToList();

    /// <summary>Where a game bought at this shop is played: the DRM it comes with (a Steam key from Fanatical is a Steam game).</summary>
    public static string? Launcher(ItadDeal d)
    {
        foreach (var name in (d.Drm?.Select(x => x.Name) ?? []).Append(d.Shop.Name))
        {
            if (name.Contains("Steam", StringComparison.OrdinalIgnoreCase)) return "Steam";
            if (name.Contains("Epic", StringComparison.OrdinalIgnoreCase)) return "Epic Games";
            if (name.Contains("GOG", StringComparison.OrdinalIgnoreCase)) return "GOG";
            if (IsMicrosoft(name) || name.Contains("Xbox", StringComparison.OrdinalIgnoreCase)) return "Xbox app";
            if (name.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) || name.Contains("Uplay", StringComparison.OrdinalIgnoreCase)) return "Ubisoft Connect";
            if (name.Contains("EA ", StringComparison.OrdinalIgnoreCase) || name.StartsWith("EA", StringComparison.Ordinal) || name.Contains("Origin", StringComparison.OrdinalIgnoreCase)) return "EA app";
            if (name.Contains("Battle.net", StringComparison.OrdinalIgnoreCase)) return "Battle.net";
            if (name.Contains("Amazon", StringComparison.OrdinalIgnoreCase)) return "Amazon Games";
        }
        return null;
    }

    /// <summary>
    /// After buying: a link that starts the install, or opens the store's app to do it. Steam installs the exact game
    /// (steam://install/appid); the others open their app's library, where the new game is waiting.
    /// </summary>
    public static string? InstallLink(string? launcher, int? steamAppId, StorePlatform p) => launcher switch
    {
        "Steam" when steamAppId is { } id => $"steam://install/{id}",
        "Steam" => "steam://open/games",
        "Epic Games" when p != StorePlatform.Linux => "com.epicgames.launcher://library",
        "Epic Games" or "GOG" when p == StorePlatform.Linux => "heroic://",
        "Ubisoft Connect" when p == StorePlatform.Windows => "uplay://",
        "Battle.net" when p == StorePlatform.Windows => "battlenet://",
        "Amazon Games" when p == StorePlatform.Windows => "amazon-games://",
        _ => null,
    };

    /// <summary>Installed already: by Steam's app id, else the same name (ignoring case, punctuation and ™/®).</summary>
    public static Local.InstalledGame? FindInstalled(string title, int? steamAppId, IReadOnlyList<Local.InstalledGame> installed)
    {
        if (steamAppId is { } id && installed.FirstOrDefault(g => g.Id == $"steam:{id}") is { } bySteam) return bySteam;
        string want = Simple(title);
        return want.Length == 0 ? null : installed.FirstOrDefault(g => Simple(g.Title) == want);
    }

    private static string Simple(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
}
