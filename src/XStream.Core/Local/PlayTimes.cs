using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>
/// Minutes played per game as Vexel saw them (~/.xstream/play-times.json): streams, and installed games whose store
/// doesn't count (Steam's are left to Steam). Kept by the game's name, so the same game on a console and in the cloud adds up.
/// </summary>
public sealed class PlayTimes
{
    /// <summary>A longer gap than this means the computer slept, or Vexel did: not played.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(90);
    private readonly string _file;
    private readonly Dictionary<string, double> _minutes;
    private string? _key;
    private DateTimeOffset _at;

    public PlayTimes(string file)
    {
        _file = file;
        try { _minutes = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(file)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { _minutes = []; }
    }

    public TimeSpan For(string name) => TimeSpan.FromMinutes(_minutes.GetValueOrDefault(Xbox.GameLibrary.NameKey(name)));

    /// <summary>Call every half minute or so with what's being played now (null: nothing).</summary>
    public void Tick(string? name, DateTimeOffset now)
    {
        string? key = name is null ? null : Xbox.GameLibrary.NameKey(name);
        if (key is { Length: > 0 } && key == _key && now - _at is var gap && gap > TimeSpan.Zero && gap <= MaxGap)
        {
            _minutes[key] = _minutes.GetValueOrDefault(key) + gap.TotalMinutes;
            try { File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_minutes)); File.Move(_file + ".tmp", _file, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        (_key, _at) = (key, now);
    }
}
