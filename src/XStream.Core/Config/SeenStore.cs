using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XStream.Core.Config;

/// <summary>
/// Which notifications you've seen or put away, so they don't come back when Vexel restarts (~/.xstream/seen.json). Only a
/// fingerprint of each is kept (no names, no messages), and it's forgotten after two months.
/// </summary>
public sealed class SeenStore
{
    public enum State { New, Seen, Gone }
    private static readonly TimeSpan Keep = TimeSpan.FromDays(60);
    private const int Most = 2000;
    private readonly string _file;
    private readonly Dictionary<string, Entry> _all;
    public sealed record Entry(State State, DateTimeOffset At);

    public SeenStore(string? file = null)
    {
        _file = file ?? Path.Combine(AppPaths.Root, "seen.json");
        Dictionary<string, Entry>? read = null;
        try { if (File.Exists(_file)) read = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        _all = (read ?? []).Where(p => p.Value is not null && DateTimeOffset.UtcNow - p.Value.At < Keep).ToDictionary(p => p.Key, p => p.Value);
    }

    /// <param name="forget">After this long it counts as new again (null: when it's forgotten anyway).</param>
    public State Of(string what, TimeSpan? forget = null) =>
        _all.TryGetValue(Mark(what), out var e) && (forget is null || DateTimeOffset.UtcNow - e.At < forget) ? e.State : State.New;

    /// <summary>Remembers them; one put away stays put away.</summary>
    public void Set(State state, params IEnumerable<string> what)
    {
        bool changed = false;
        foreach (var w in what)
        {
            string m = Mark(w);
            if (_all.TryGetValue(m, out var had) && (had.State == state || had.State == State.Gone)) { if (state != State.Gone) continue; }
            _all[m] = new(state, DateTimeOffset.UtcNow);
            changed = true;
        }
        if (!changed) return;
        foreach (var old in _all.OrderByDescending(p => p.Value.At).Skip(Most).Select(p => p.Key).ToList()) _all.Remove(old);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".new", JsonSerializer.Serialize(_all));
            File.Move(_file + ".new", _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string Mark(string what) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("vexel-seen:" + what)), 0, 12);
}
