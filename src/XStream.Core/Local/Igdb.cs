using System.Text;
using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>
/// How long games take to finish, from IGDB, with your own (free) Twitch developer client. Each game is asked about once
/// and kept for two months (~/.xstream/time-to-beat.json); only when it's suggested or its page is open.
/// </summary>
public sealed class Igdb(Func<(string Id, string Secret)> keys, string file, HttpClient? http = null)
{
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly HttpClient _http = http ?? Shared;
    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _token, _tokenFor;
    private DateTimeOffset _tokenUntil;
    private Dictionary<string, Entry>? _known;

    public sealed class Entry { public double? Hours { get; set; } public DateTimeOffset At { get; set; } }

    public bool On => keys() is { Id.Length: > 0, Secret.Length: > 0 };

    /// <summary>What's known already (null: nothing, or not asked).</summary>
    public double? Known(string title) => Load().TryGetValue(Xbox.GameLibrary.NameKey(title), out var e) ? e.Hours : null;

    /// <summary>Hours to finish at an ordinary pace. Null: not known, no key, or no answer.</summary>
    public async Task<double?> HoursAsync(string title)
    {
        string key = Xbox.GameLibrary.NameKey(title);
        if (key.Length == 0) return null;
        if (Load().TryGetValue(key, out var e) && DateTimeOffset.UtcNow - e.At < TimeSpan.FromDays(60)) return e.Hours;
        if (!On) return null;
        await _one.WaitAsync();
        try
        {
            if (await TokenAsync() is not { } token) return null;
            string games = await AskAsync("games", $"search \"{title.Replace("\\", "").Replace("\"", "")}\"; fields name; limit 10;", token);
            double? hours = null;
            if (Match(games, key) is { } id) hours = Time(await AskAsync("game_time_to_beats", $"fields hastily,normally,completely; where game_id = {id};", token));
            Load()[key] = new Entry { Hours = hours, At = DateTimeOffset.UtcNow };
            Save();
            await Task.Delay(300); // four questions a second at most
            return hours;
        }
        catch (Exception x) when (x is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return null; }
        finally { _one.Release(); }
    }

    private async Task<string?> TokenAsync()
    {
        var (id, secret) = keys();
        if (_token is not null && _tokenFor == id && DateTimeOffset.UtcNow < _tokenUntil) return _token;
        var body = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = id, ["client_secret"] = secret, ["grant_type"] = "client_credentials" });
        using var r = await _http.PostAsync("https://id.twitch.tv/oauth2/token", body);
        if (!r.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        _token = OwnedGames.Text(doc.RootElement, "access_token");
        _tokenFor = id;
        _tokenUntil = DateTimeOffset.UtcNow.AddSeconds(doc.RootElement.TryGetProperty("expires_in", out var s) && s.TryGetInt32(out int n) ? Math.Max(60, n - 300) : 3600);
        return _token;
    }

    private async Task<string> AskAsync(string what, string query, string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.igdb.com/v4/" + what) { Content = new StringContent(query, Encoding.UTF8, "text/plain") };
        req.Headers.Add("Client-ID", keys().Id);
        req.Headers.Authorization = new("Bearer", token);
        using var r = await _http.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadAsStringAsync();
    }

    /// <summary>The game with exactly this name. Public for tests.</summary>
    public static string? Match(string json, string key)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind != JsonValueKind.Array ? null
            : doc.RootElement.EnumerateArray().Where(g => OwnedGames.Text(g, "name") is { } n && Xbox.GameLibrary.NameKey(n) == key && g.TryGetProperty("id", out _)).Select(g => g.GetProperty("id").GetRawText()).FirstOrDefault();
    }

    /// <summary>Seconds, as hours: the ordinary pace, else the quickest, else everything. Public for tests.</summary>
    public static double? Time(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return null;
        var e = doc.RootElement[0];
        foreach (var n in new[] { "normally", "hastily", "completely" })
            if (e.TryGetProperty(n, out var v) && v.TryGetDouble(out double s) && s > 0) return Math.Round(s / 3600, 1);
        return null;
    }

    private Dictionary<string, Entry> Load()
    {
        if (_known is not null) return _known;
        try { return _known = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(file)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return _known = []; }
    }

    private void Save()
    {
        try { File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(_known)); File.Move(file + ".tmp", file, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
