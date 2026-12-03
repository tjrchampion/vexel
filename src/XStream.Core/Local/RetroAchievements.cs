using System.Globalization;
using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>
/// Your achievements in emulated games, from retroachievements.org with your own web API key. Only asked when a game's
/// page opens; the list of your games is kept for ten minutes.
/// </summary>
public sealed class RetroAchievements(HttpClient? http = null)
{
    private const string Api = "https://retroachievements.org/API/";
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly HttpClient _http = http ?? Shared;
    private IReadOnlyList<RetroGame> _games = [];
    private DateTime _at;
    private string _for = "";

    public sealed record RetroGame(int Id, string Title, string System, int Got, int Total);

    /// <summary>Your progress in a game by this name (on this system, if it's said). Null: none, or not a game of yours there.</summary>
    public async Task<AchievementSummary?> FindAsync(string user, string key, string title, string? system = null)
    {
        if (user.Length == 0 || key.Length == 0) return null;
        string who = $"u={Uri.EscapeDataString(user)}&y={Uri.EscapeDataString(key)}";
        if (_for != who || DateTime.UtcNow - _at > TimeSpan.FromMinutes(10))
        {
            _games = ParseGames(await _http.GetStringAsync(Api + "API_GetUserCompletionProgress.php?c=500&o=0&" + who));
            (_at, _for) = (DateTime.UtcNow, who);
        }
        if (Match(_games, title, system) is not { } g) return null;
        var recent = ParseRecent(await _http.GetStringAsync($"{Api}API_GetGameInfoAndUserProgress.php?g={g.Id}&{who}"));
        return new AchievementSummary(g.Got, g.Total, recent);
    }

    /// <summary>The game with this name; with more than one, the one on this system, then the one you've most in. Public for tests.</summary>
    public static RetroGame? Match(IReadOnlyList<RetroGame> games, string title, string? system)
    {
        string key = Xbox.GameLibrary.NameKey(title);
        return key.Length == 0 ? null : games.Where(g => g.Total > 0 && g.Title.Split('|').Any(t => Xbox.GameLibrary.NameKey(t) == key))
            .OrderByDescending(g => system is not null && SameSystem(g.System, system)).ThenByDescending(g => g.Got).FirstOrDefault();
    }

    /// <summary>"SNES/Super Famicom" and "Super Nintendo" don't share words; the short names listed by both sides do.</summary>
    private static bool SameSystem(string theirs, string ours) =>
        theirs.Split('/').Any(t => ours.Contains(t.Trim(), StringComparison.OrdinalIgnoreCase) || t.Contains(ours, StringComparison.OrdinalIgnoreCase));

    /// <summary>Public for tests.</summary>
    public static IReadOnlyList<RetroGame> ParseGames(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<RetroGame>();
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Results", out var r) && r.ValueKind == JsonValueKind.Array)
            foreach (var g in r.EnumerateArray())
                if (OwnedGames.Text(g, "Title") is { } title) list.Add(new(Int(g, "GameID"), title, OwnedGames.Text(g, "ConsoleName") ?? "", Int(g, "NumAwarded"), Int(g, "MaxPossible")));
        return list;
    }

    /// <summary>The newest three you've earned. Public for tests.</summary>
    public static IReadOnlyList<UnlockedAchievement> ParseRecent(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("Achievements", out var a) || a.ValueKind != JsonValueKind.Object) return [];
        return a.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Object && OwnedGames.Text(v, "DateEarned") is { Length: > 0 })
            .Select(v => new UnlockedAchievement(OwnedGames.Text(v, "Title") ?? "", OwnedGames.Text(v, "Description") ?? "",
                DateTimeOffset.TryParse(OwnedGames.Text(v, "DateEarned"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null))
            .OrderByDescending(u => u.When).Take(3).ToList();
    }

    private static int Int(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i
        : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out i) ? i : 0 : 0;
}
