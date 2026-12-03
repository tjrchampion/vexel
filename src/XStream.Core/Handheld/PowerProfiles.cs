using System.Text.Json;

namespace XStream.Core.Handheld;

/// <summary>
/// Everything the quick menu sets, for a game or for when no game is on: power limit, brightness, performance mode
/// (0 Quiet, 1 Balanced, 2 Performance), fan at full speed, volume, resolution ("1920x1080"), refresh rate, CPU boost
/// the lights ("#RRGGBB" or "off") and the controller mode. Only what you changed is set; the rest follows the default.
/// </summary>
public sealed record PowerProfile
{
    public string? Title { get; init; }
    public int? Power { get; init; }
    public int? Brightness { get; init; }
    public int? Mode { get; init; }
    public bool? FanMax { get; init; }
    public int? Volume { get; init; }
    public string? Resolution { get; init; }
    public int? RefreshRate { get; init; }
    public bool? CpuBoost { get; init; }
    public string? Lights { get; init; }
    /// <summary>The ROG Ally's controller mode: "gamepad", "desktop" or "auto".</summary>
    public string? Controller { get; init; }
    /// <summary>AMD (Windows): Fluid Motion Frames, Radeon Super Resolution, and the frame rate limit (0: none).</summary>
    public bool? FrameGeneration { get; init; }
    public bool? SuperResolution { get; init; }
    public int? FrameLimit { get; init; }
    /// <summary>The performance display over the game: "off", "small" or "full".</summary>
    public string? Stats { get; init; }
    public bool IsEmpty => Power is null && Brightness is null && Mode is null && FanMax is null && Volume is null
        && Resolution is null && RefreshRate is null && CpuBoost is null && Lights is null && Controller is null
        && FrameGeneration is null && SuperResolution is null && FrameLimit is null && Stats is null;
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
        return new PowerProfile
        {
            Title = g.Title, Power = g.Power ?? d.Power, Brightness = g.Brightness ?? d.Brightness,
            Mode = g.Mode ?? d.Mode, FanMax = g.FanMax ?? d.FanMax, Volume = g.Volume ?? d.Volume,
            Resolution = g.Resolution ?? d.Resolution, RefreshRate = g.RefreshRate ?? d.RefreshRate,
            CpuBoost = g.CpuBoost ?? d.CpuBoost, Lights = g.Lights ?? d.Lights, Controller = g.Controller ?? d.Controller,
            FrameGeneration = g.FrameGeneration ?? d.FrameGeneration, SuperResolution = g.SuperResolution ?? d.SuperResolution,
            FrameLimit = g.FrameLimit ?? d.FrameLimit, Stats = g.Stats ?? d.Stats,
        };
    }

    /// <summary>Saves a change: to the game's profile while one is on (null: the default).</summary>
    /// <summary>Saves any change (the newer settings: volume, display, CPU boost, lights) to the game's profile, or the default.</summary>
    public void Change(string? game, string? title, Func<PowerProfile, PowerProfile> change)
    {
        if (game is null) _saved.Default = change(Default);
        else
        {
            var g = change(For(game) ?? new PowerProfile());
            _saved.Games[game] = g with { Title = title ?? g.Title };
        }
        Write();
    }

    /// <param name="forgetPower">Clear the saved power limit (a maker's mode that sets its own was picked).</param>
    /// <param name="forgetMode">Clear the saved mode (the power limit was moved, which leaves a maker's mode).</param>
    public void Save(string? game, string? title, int? power = null, int? brightness = null, int? mode = null, bool? fanMax = null,
        bool forgetPower = false, bool forgetMode = false)
    {
        PowerProfile Change(PowerProfile p) => p with
        {
            Power = forgetPower ? null : power ?? p.Power,
            Brightness = brightness ?? p.Brightness,
            Mode = forgetMode ? null : mode ?? p.Mode,
            FanMax = fanMax ?? p.FanMax,
        };
        if (game is null) _saved.Default = Change(Default);
        else
        {
            var g = Change(For(game) ?? new PowerProfile());
            _saved.Games[game] = g with { Title = title ?? g.Title };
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
