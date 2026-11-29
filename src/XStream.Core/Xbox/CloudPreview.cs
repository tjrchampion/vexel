namespace XStream.Core.Xbox;

/// <summary>
/// How Home lays out the public cloud catalogue before an Xbox account is connected: "New in Xbox Cloud Gaming" (newest
/// releases with art), then a row per genre, newest first, each game once.
/// </summary>
public static class CloudPreview
{
    public const string NewRow = "New in Xbox Cloud Gaming";

    /// <summary>Genre rows, in this order, as the catalogue names its categories; a genre needs four games to get a row.</summary>
    public static readonly (string Category, string Row)[] Genres =
    [
        ("Shooter", "Shooters"), ("Action & adventure", "Action and adventure"), ("Racing & flying", "Racing and flying"),
        ("Role playing", "Role-playing"), ("Family & kids", "Family"), ("Sports", "Sports"), ("Strategy", "Strategy"),
    ];

    public static IReadOnlyList<(CloudGame Game, string Row)> Arrange(IReadOnlyList<CloudGame> catalog, int rowSize = 16)
    {
        var picked = new List<(CloudGame, string)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in catalog.Where(g => g.HeroUrl is not null || g.PosterUrl is not null)
                     .OrderByDescending(g => g.Released ?? DateTimeOffset.MinValue).Take(rowSize))
            if (used.Add(g.ProductId)) picked.Add((g, NewRow));
        foreach (var (category, row) in Genres)
        {
            var games = catalog.Where(g => !used.Contains(g.ProductId) && (g.Genres?.Contains(category, StringComparer.OrdinalIgnoreCase) ?? false))
                .OrderByDescending(g => g.Released ?? DateTimeOffset.MinValue).Take(rowSize).ToList();
            if (games.Count < 4) continue;
            foreach (var g in games) { used.Add(g.ProductId); picked.Add((g, row)); }
        }
        return picked;
    }
}
