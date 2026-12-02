using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>A game's achievements: how many you have, and the newest.</summary>
public sealed record AchievementSummary(int Unlocked, int Total, IReadOnlyList<UnlockedAchievement> Recent);
public sealed record UnlockedAchievement(string Name, string Description, DateTimeOffset? When);

/// <summary>
/// A Steam game's achievements, from the cache Steam keeps of its library pages (userdata/&lt;account&gt;/config/librarycache/
/// &lt;appid&gt;.json): as of the last time Steam showed that game's page. Only read, nothing asked of Steam's servers.
/// </summary>
public static class SteamAchievements
{
    public static AchievementSummary? Find(string appId, IReadOnlyList<string> steamRoots)
    {
        AchievementSummary? best = null;
        foreach (var dir in steamRoots.SelectMany(Steam.SteamShortcuts.UserConfigDirs))
        {
            string file = Path.Combine(dir, "librarycache", appId + ".json");
            try
            {
                if (File.Exists(file) && Parse(File.ReadAllText(file)) is { } s && (best is null || s.Unlocked > best.Unlocked)) best = s;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return best;
    }

    /// <summary>[["achievements",{"data":{"nTotal":…,"nAchieved":…,"vecHighlight":[…]}}], …]. Public for tests.</summary>
    public static AchievementSummary? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var pair in doc.RootElement.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2 || pair[0].ValueKind != JsonValueKind.String || pair[0].GetString() != "achievements") continue;
                if (pair[1].ValueKind != JsonValueKind.Object || !pair[1].TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) return null;
                int total = Int(d, "nTotal"), got = Int(d, "nAchieved");
                if (total <= 0) return null;
                var recent = new List<UnlockedAchievement>();
                if (d.TryGetProperty("vecHighlight", out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var a in list.EnumerateArray())
                        if (a.TryGetProperty("bAchieved", out var ok) && ok.ValueKind == JsonValueKind.True)
                            recent.Add(new(Text(a, "strName"), Text(a, "strDescription"), Int(a, "rtUnlocked") is > 0 and var t ? DateTimeOffset.FromUnixTimeSeconds(t) : null));
                return new(got, total, recent.OrderByDescending(r => r.When).Take(3).ToList());
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;
    private static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
