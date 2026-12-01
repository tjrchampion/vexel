using System.Text.Json;

namespace XStream.Core.Handheld;

/// <summary>Power limit and brightness for a game, or for when no game is on. Only what you changed is set.</summary>
public sealed record PowerProfile
{
    public string? Title { get; init; }
    public int? Power { get; init; }
    public int? Brightness { get; init; }
    public bool IsEmpty => Power is null && Brightness is null;
}

/// <summary>
/// Per-game profiles (~/.xstream/power-profiles.json). Changing the power limit or brightness while a game is on saves
/// it to that game's profile, automatically; with no game on, to the default. A game's profile is applied when it
/// starts, and the default (or how things were before it) when it ends.
/// </summary>
public sealed class PowerProfiles
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _file;
    private Saved _saved;

    public PowerProfiles(string? file = null)
    {
        _file = file ?? Path.Combine(Config.AppPaths.Root, "power-profiles.json");
        _saved = Load(_file);
    }

    public PowerProfile Default => _saved.Default ?? new PowerProfile();
    public IReadOnlyDictionary<string, PowerProfile> Games => _saved.Games;

    /// <summary>The game's own profile, or null.</summary>
    public PowerProfile? For(string? game) => game is not null && _saved.Games.TryGetValue(game, out var p) && !p.IsEmpty ? p : null;

    /// <summary>What applies while this game is on: its own values, falling back to the default's for the rest.</summary>
    public PowerProfile Effective(string? game)
    {
        var d = Default;
        if (For(game) is not { } g) return d;
        return new PowerProfile { Title = g.Title, Power = g.Power ?? d.Power, Brightness = g.Brightness ?? d.Brightness };
    }

    /// <summary>Saves a change: to the game's profile while one is on (null: the default).</summary>
    public void Save(string? game, string? title, int? power = null, int? brightness = null)
    {
        if (game is null)
        {
            var d = Default;
            _saved.Default = d with { Power = power ?? d.Power, Brightness = brightness ?? d.Brightness };
        }
        else
        {
            var g = For(game) ?? new PowerProfile();
            _saved.Games[game] = g with { Title = title ?? g.Title, Power = power ?? g.Power, Brightness = brightness ?? g.Brightness };
        }
        Write();
    }

    /// <summary>The game goes back to the default.</summary>
    public void Reset(string game)
    {
        if (_saved.Games.Remove(game)) Write();
    }

    private void Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_saved, Json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    private static Saved Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is { } s)
                return new Saved { Default = s.Default, Games = new(s.Games ?? [], StringComparer.Ordinal) };
        }
        catch { /* start again */ }
        return new Saved();
    }

    private sealed class Saved
    {
        public PowerProfile? Default { get; set; }
        public Dictionary<string, PowerProfile> Games { get; set; } = new(StringComparer.Ordinal);
    }
}
