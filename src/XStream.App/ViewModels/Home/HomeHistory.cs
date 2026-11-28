using System.Text.Json;
using XStream.Core.Config;

namespace XStream.App.ViewModels.Home;

/// <summary>
/// When each Home game was last started from Vexel (~/.xstream/home-history.json), so "Jump back in" can mix
/// sources fairly: Xbox knows when you last played anything, the cloud and other devices only know what Vexel saw.
/// </summary>
public sealed class HomeHistory
{
    private const int Keep = 200;
    private readonly string _file;
    private readonly Dictionary<string, DateTimeOffset> _played;

    public HomeHistory(string? file = null)
    {
        _file = file ?? Path.Combine(AppPaths.Root, "home-history.json");
        _played = Load(_file);
    }

    public DateTimeOffset? LastPlayed(string key) => _played.TryGetValue(key, out var t) ? t : null;

    public void Played(string key, DateTimeOffset? when = null)
    {
        _played[key] = when ?? DateTimeOffset.Now;
        if (_played.Count > Keep)
            foreach (var old in _played.OrderBy(p => p.Value).Take(_played.Count - Keep).Select(p => p.Key).ToList())
                _played.Remove(old);
        try
        {
            string tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_played));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (IOException) { /* next time */ }
        catch (UnauthorizedAccessException) { }
    }

    private static Dictionary<string, DateTimeOffset> Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(file)) is { } d)
                return d;
        }
        catch { /* start again */ }
        return [];
    }
}
