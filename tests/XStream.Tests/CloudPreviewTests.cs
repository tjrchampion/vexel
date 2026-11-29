using System.Text.Json.Nodes;
using XStream.Core.Xbox;

/// <summary>Home before an Xbox account is connected: the public cloud catalogue, read and laid out.</summary>
static class CloudPreviewTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static JsonNode Product(string title, string? xcloud, string released, params string[] genres) => new JsonObject
    {
        ["ProductTitle"] = title, ["PublisherName"] = "Studio", ["XCloudTitleId"] = xcloud, ["OriginalReleaseDate"] = released,
        ["Image_Poster"] = new JsonObject { ["URL"] = "//store-images.s-microsoft.com/poster" },
        ["LocalizedCategories"] = new JsonArray(genres.Select(g => (JsonNode)g!).ToArray()),
    };

    public static readonly (string, Action)[] All =
    [
        ("Cloud preview: the public list's ids, keeping only games the catalogue marks as streamable", () =>
        {
            var list = JsonNode.Parse("""[{"siglId":"x","title":"All games"},{"id":"9AAA"},{"id":"9BBB"},{"id":"9CCC"}]""");
            var ids = XboxLibrary.ParseList(list);
            Eq(3, ids.Count, "ids (the first entry describes the list)");
            var info = new Dictionary<string, JsonNode>
            {
                ["9AAA"] = Product("Cloudy", "CLOUDY", "2026-05-01"),
                ["9BBB"] = Product("Console only", null, "2026-06-01"),
                // 9CCC: the catalogue had nothing for it
            };
            var games = XboxLibrary.PublicCloudGames(ids, info);
            Eq(1, games.Count, "streamable only");
            Eq("Cloudy", games[0].Name); Eq("CLOUDY", games[0].TitleId, "the xCloud title id"); Eq("9AAA", games[0].ProductId);
            True(!games[0].Entitled, "not entitled: playing still needs a sign-in");
            Eq("https://store-images.s-microsoft.com/poster", games[0].PosterUrl, "https art");
        }),
        ("Cloud preview: new releases first, then genre rows of four or more, each game once", () =>
        {
            var games = new List<CloudGame>();
            for (int i = 0; i < 20; i++)
                games.Add(new CloudGame($"T{i}", $"P{i}", $"Game {i}", "Studio", null, "https://x/p.jpg", null, false, false,
                    i % 2 == 0 ? ["Shooter"] : ["Sports"], new DateTimeOffset(2020 + i % 7, 1, 1 + i, 0, 0, 0, TimeSpan.Zero)));
            games.Add(new CloudGame("TN", "PN", "No art", "Studio", null, null, null, false, false, ["Shooter"], DateTimeOffset.UtcNow));
            var rows = CloudPreview.Arrange(games, rowSize: 4);
            var newest = rows.Where(r => r.Row == CloudPreview.NewRow).Select(r => r.Game).ToList();
            Eq(4, newest.Count, "new row size");
            True(newest.All(g => g.PosterUrl is not null), "the new row needs art");
            True(newest.Zip(newest.Skip(1)).All(p => p.First.Released >= p.Second.Released), "newest first");
            Eq(rows.Count, rows.Select(r => r.Game.ProductId).Distinct().Count(), "each game once");
            True(rows.Any(r => r.Row == "Shooters") && rows.Any(r => r.Row == "Sports"), "genre rows");
            True(!rows.Any(r => r.Row == "Strategy"), "no strategy games: no row");
            Eq(0, CloudPreview.Arrange([]).Count, "empty catalogue");
        }),
    ];
}
