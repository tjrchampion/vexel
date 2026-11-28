namespace XStream.Core.Xbox;

/// <summary>Which games the library shows: everything, only games on the console, or only games you can play in the cloud.</summary>
public enum LibraryFilter { All, Console, Cloud }

/// <summary>A game the account played recently (console title history or cloud), for the "not installed" row.</summary>
/// <param name="TitleId">Console title id from title history, or the cloud title id from cloud history.</param>
public sealed record PlayedGame(string TitleId, string? ProductId, string Name);

/// <summary>An installed console game, and the same game in the cloud catalogue if it's there.</summary>
public sealed record LibraryEntry(ConsoleGame Game, CloudGame? Cloud);

/// <summary>
/// What the library shows: the installed games that pass the filter and search, and cloud games that aren't
/// installed (recently played ones, or search matches from the whole catalogue).
/// </summary>
public sealed record LibraryView(IReadOnlyList<LibraryEntry> Installed, IReadOnlyList<CloudGame> CloudOnly, bool Searching);

/// <summary>
/// The cloud catalogue looked up by store product id (the same id a console uses), else by name, for matching
/// console games against cloud games. Names are compared loosely: case, accents, ™ and ® and edition words
/// such as "Standard Edition" or "Xbox Series X|S" don't count.
/// </summary>
public sealed class CloudCatalogue
{
    private readonly Dictionary<string, CloudGame> _byProduct = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CloudGame> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CloudGame> _byTitle = new(StringComparer.OrdinalIgnoreCase);

    public CloudCatalogue(IEnumerable<CloudGame> games)
    {
        Games = games.ToList();
        foreach (var g in Games)
        {
            if (g.ProductId.Length > 0) _byProduct.TryAdd(g.ProductId, g);
            if (g.TitleId.Length > 0) _byTitle.TryAdd(g.TitleId, g);
            if (GameLibrary.NameKey(g.Name) is { Length: > 0 } k) _byName.TryAdd(k, g);
        }
    }

    public static CloudCatalogue Empty { get; } = new([]);

    public IReadOnlyList<CloudGame> Games { get; }
    public int Count => Games.Count;

    /// <summary>
    /// The cloud version of a game, by product id first, then the cloud title id (what cloud history reports),
    /// then by name. Null if it isn't in the catalogue.
    /// </summary>
    public CloudGame? Find(string? productId, string? name, string? cloudTitleId = null)
    {
        if (productId is { Length: > 0 } && _byProduct.TryGetValue(productId, out var g)) return g;
        if (cloudTitleId is { Length: > 0 } && _byTitle.TryGetValue(cloudTitleId, out g)) return g;
        return name is { Length: > 0 } && GameLibrary.NameKey(name) is { Length: > 0 } k && _byName.TryGetValue(k, out g) ? g : null;
    }
}

/// <summary>
/// Games installed on the account's consoles, looked up from a cloud game ("On Living Room"). Consoles are searched
/// in the order given, so put the one you'd rather play on first.
/// </summary>
public sealed class InstalledIndex
{
    private readonly Dictionary<string, (string Console, ConsoleGame Game)> _byProduct = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Console, ConsoleGame Game)> _byName = new(StringComparer.Ordinal);

    public InstalledIndex(IEnumerable<(string Console, IReadOnlyList<ConsoleGame> Games)> consoles)
    {
        foreach (var (console, games) in consoles)
            foreach (var g in games)
            {
                if (g.ProductId.Length > 0) _byProduct.TryAdd(g.ProductId, (console, g));
                if (GameLibrary.NameKey(g.Name) is { Length: > 0 } k) _byName.TryAdd(k, (console, g));
            }
    }

    /// <summary>The console a cloud game is installed on, and the game there, or null.</summary>
    public (string Console, ConsoleGame Game)? Find(CloudGame g)
    {
        if (g.ProductId.Length > 0 && _byProduct.TryGetValue(g.ProductId, out var hit)) return hit;
        return GameLibrary.NameKey(g.Name) is { Length: > 0 } k && _byName.TryGetValue(k, out hit) ? hit : null;
    }
}

/// <summary>
/// One library across the console and the cloud: marks installed games that can also be streamed from the cloud,
/// suggests recently played games that aren't installed but are in the cloud, and filters and searches both.
/// </summary>
public static class GameLibrary
{
    // Words on the end of a store name that don't make it a different game (longest first, so "for windows 10" goes whole).
    private static readonly string[] Suffixes = new[]
    {
        "standard edition", "xbox series x s", "xbox series xs", "xbox one", "for xbox one", "xbox one edition",
        "windows", "windows 10", "for windows 10", "pc", "game preview", "xbox edition",
    }.OrderByDescending(x => x.Length).ToArray();

    /// <summary>A name for matching: normalised like search ("Forza Horizon 5 Standard Edition" -> "forza horizon 5").</summary>
    public static string NameKey(string name)
    {
        var k = CloudSearch.Normalize(name);
        bool cut = true;
        while (cut)
        {
            cut = false;
            foreach (var s in Suffixes)
                if (k.Length > s.Length && k.EndsWith(" " + s, StringComparison.Ordinal))
                {
                    k = k[..^(s.Length + 1)];
                    cut = true;
                }
        }
        return k;
    }

    /// <summary>Every word of the search is somewhere in the name (same forgiving rules as the Cloud page).</summary>
    public static bool Matches(string name, string? query)
    {
        var words = CloudSearch.Normalize(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        var n = CloudSearch.Normalize(name);
        return words.All(n.Contains);
    }

    /// <summary>
    /// The library for one console. Installed games come first, each with its cloud version if there is one
    /// (the Cloud filter keeps only those). Below them, cloud games that aren't installed: with no search, the
    /// recently played ones (in the order given); with a search, matches from the whole cloud catalogue.
    /// The Console filter shows no cloud-only games.
    /// </summary>
    public static LibraryView Build(IReadOnlyList<ConsoleGame> installed, IReadOnlyList<PlayedGame> recent, CloudCatalogue cloud,
        LibraryFilter filter = LibraryFilter.All, string? query = null, int maxCloudOnly = 12)
    {
        bool searching = CloudSearch.Normalize(query ?? "").Length > 0;
        var products = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var shown = new List<LibraryEntry>();
        foreach (var g in installed)
        {
            if (g.ProductId.Length > 0) products.Add(g.ProductId);
            names.Add(NameKey(g.Name));
            var c = cloud.Find(g.ProductId, g.Name);
            if (filter == LibraryFilter.Cloud && c is null) continue;
            if (!Matches(g.Name, query)) continue;
            shown.Add(new LibraryEntry(g, c));
        }

        bool IsInstalled(CloudGame c) => (c.ProductId.Length > 0 && products.Contains(c.ProductId)) || names.Contains(NameKey(c.Name));

        var cloudOnly = new List<CloudGame>();
        if (filter != LibraryFilter.Console && maxCloudOnly > 0)
        {
            var seen = new HashSet<CloudGame>(ReferenceEqualityComparer.Instance);
            IEnumerable<CloudGame> candidates = searching
                ? CloudSearch.Filter(cloud.Games, query)
                : recent.Select(r => cloud.Find(r.ProductId, r.Name, r.TitleId)).OfType<CloudGame>();
            foreach (var c in candidates)
            {
                if (IsInstalled(c) || !seen.Add(c)) continue;
                cloudOnly.Add(c);
                if (cloudOnly.Count >= maxCloudOnly) break;
            }
        }
        return new LibraryView(shown, cloudOnly, searching);
    }
}
