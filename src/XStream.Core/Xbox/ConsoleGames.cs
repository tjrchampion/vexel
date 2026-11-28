namespace XStream.Core.Xbox;

/// <summary>
/// Something installed on a console, as /lists/installedApps reports it.
/// </summary>
/// <param name="ProductId">Microsoft Store product id: what "start this game" sends. Empty for sideloaded apps.</param>
/// <param name="IsGame">The console counts it as a game (not an app such as Netflix).</param>
/// <param name="ParentId">Set for add-ons and DLC, which belong to a game and can't be started on their own.</param>
public sealed record InstalledApp(string ProductId, string TitleId, string Name, bool IsGame,
    DateTimeOffset? LastActive = null, string? ParentId = null);

/// <summary>A game on a console that Vexel can start: installed, with a store id, and art if we found any.</summary>
/// <param name="HeroUrl">Wide key art (from the account's title history or a title lookup), or null.</param>
/// <param name="LastPlayed">When this account last played it (title history, else the console's last use), or null.</param>
public sealed record ConsoleGame(string TitleId, string ProductId, string Name, string? HeroUrl, DateTimeOffset? LastPlayed);

/// <summary>
/// Puts together the "Your games" list for a console: what's installed on it (the only games that can be
/// started: launching anything else just opens its Store page), most recently played first, with names and
/// art from the account's title history where it has them.
/// </summary>
public static class ConsoleGames
{
    /// <summary>
    /// Installed games, recently played first (title history, then the console's own last-used time), then the
    /// rest by name. Apps, add-ons and things without a store id are left out, except an "app" the account has
    /// played as a game (some older titles report <c>isGame: false</c>).
    /// </summary>
    public static IReadOnlyList<ConsoleGame> Merge(IReadOnlyList<InstalledApp> installed, IReadOnlyList<LibraryGame> recent)
    {
        var played = new Dictionary<string, LibraryGame>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in recent)
        {
            if (g.TitleId.Length > 0) played.TryAdd(g.TitleId, g);
            if (g.ProductId is { Length: > 0 } p) played.TryAdd(p, g);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var games = new List<ConsoleGame>();
        foreach (var a in installed)
        {
            if (a.ProductId.Length == 0 || a.ParentId is { Length: > 0 }) continue;
            played.TryGetValue(a.TitleId, out var h);
            if (h is null) played.TryGetValue(a.ProductId, out h);
            if (!a.IsGame && h is null) continue;
            if (!seen.Add(a.ProductId)) continue; // a game installed on two drives is listed twice
            string name = a.Name.Length > 0 ? a.Name : h?.Name ?? "";
            if (name.Length == 0) continue;
            games.Add(new ConsoleGame(a.TitleId, a.ProductId, h?.Name is { Length: > 0 } hn ? hn : name, h?.HeroUrl,
                h is { LastPlayed: var lp } && lp != default ? lp : a.LastActive));
        }
        return games
            .OrderByDescending(g => g.LastPlayed.HasValue)
            .ThenByDescending(g => g.LastPlayed)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>The installed game with this store product id (or title id), or null if it isn't on the console.</summary>
    public static InstalledApp? Find(IReadOnlyList<InstalledApp> installed, string productOrTitleId) =>
        installed.FirstOrDefault(a => a.ParentId is not { Length: > 0 }
            && (a.ProductId.Equals(productOrTitleId, StringComparison.OrdinalIgnoreCase)
                || (a.TitleId.Length > 0 && a.TitleId.Equals(productOrTitleId, StringComparison.OrdinalIgnoreCase))));
}
