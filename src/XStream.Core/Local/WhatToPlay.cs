namespace XStream.Core.Local;

/// <summary>What you're in the mood for.</summary>
public enum PlayMood { Anything, CarryOn, New, OldFavourite, Short }

/// <summary>A game that could be suggested, and what's known of it.</summary>
/// <param name="Hours">How long it takes to finish, when known.</param>
public sealed record PlayCandidate(string Key, string Title, DateTimeOffset? LastPlayed, TimeSpan Played, bool Favourite, bool Here, double? Hours = null);

public sealed record PlaySuggestion(PlayCandidate Game, string Reason);

/// <summary>Suggests what to play from your own games: what you were in the middle of, haven't started, or used to love. Nothing leaves the computer.</summary>
public static class WhatToPlay
{
    /// <summary>Up to <paramref name="count"/> games, each with why. <paramref name="seen"/> ones come last.</summary>
    public static IReadOnlyList<PlaySuggestion> Pick(IEnumerable<PlayCandidate> games, PlayMood mood, DateTimeOffset now, Random random, IReadOnlySet<string>? seen = null, int count = 3)
    {
        var list = games.Select(g => (Game: g, Score: Score(g, mood, now))).Where(x => x.Score > 0)
            .OrderBy(x => seen?.Contains(x.Game.Key) == true)
            .ThenByDescending(x => x.Score + random.NextDouble() * 3).ToList();
        return list.Take(count).Select(x => new PlaySuggestion(x.Game, Reason(x.Game, mood, now))).ToList();
    }

    private static double Days(PlayCandidate g, DateTimeOffset now) => g.LastPlayed is { } at ? Math.Max(0, (now - at).TotalDays) : double.PositiveInfinity;
    private static bool Started(PlayCandidate g) => g.LastPlayed is not null || g.Played.TotalMinutes >= 10;

    /// <summary>Nothing (0): not for this mood. Public for tests.</summary>
    public static double Score(PlayCandidate g, PlayMood mood, DateTimeOffset now)
    {
        double days = Days(g, now), hours = g.Played.TotalHours;
        double s = (g.Favourite ? 2 : 0) + (g.Here ? 1.5 : 0);
        bool nearEnd = g.Hours is { } h && hours > 0 && hours < h && h - hours <= 4;
        switch (mood)
        {
            case PlayMood.CarryOn:
                return Started(g) && days is < 90 ? s + 4 - days / 30 + (nearEnd ? 3 : 0) : 0;
            case PlayMood.New:
                return Started(g) ? 0 : s + 2;
            case PlayMood.OldFavourite:
                return Started(g) && days > 60 && (g.Favourite || hours >= 5) ? s + Math.Min(4, hours / 10) : 0;
            case PlayMood.Short:
                return g.Hours is { } len ? len <= 8 || nearEnd ? s + 4 - len / 4 : 0 : 0;
            default:
                return s + (Started(g) ? days < 30 ? 2.5 : days > 120 && hours >= 5 ? 2 : 1 : 2) + (nearEnd ? 3 : 0);
        }
    }

    private static string Reason(PlayCandidate g, PlayMood mood, DateTimeOffset now)
    {
        double days = Days(g, now), hours = g.Played.TotalHours;
        if (g.Hours is { } len && hours > 0 && hours < len && len - hours <= 4) return $"About {Hours(len - hours)} left";
        if (!Started(g)) return g.Hours is { } n ? $"Not started · takes about {Hours(n)}" : g.Favourite ? "A favourite you haven't started" : "You haven't started it";
        if (days > 60) return hours >= 5 ? $"{Hours(hours)} played, last in {g.LastPlayed!.Value.ToLocalTime():MMMM yyyy}" : double.IsInfinity(days) ? $"{Hours(hours)} played" : $"Not since {g.LastPlayed!.Value.ToLocalTime():MMMM yyyy}";
        if (days < 2) return "Where you left off";
        return g.LastPlayed is null ? $"{Hours(hours)} played" : $"Last played {(int)days} days ago";
    }

    private static string Hours(double h) => h < 1 ? $"{Math.Max(10, Math.Round(h * 6) * 10):0} min" : h < 10 ? $"{Math.Round(h * 2) / 2:0.#} h".Replace(',', '.') : $"{Math.Round(h):0} h";
}
