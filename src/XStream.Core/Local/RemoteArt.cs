using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>One picture offered for a game: where it is, and where it's from.</summary>
public sealed record ArtChoice(string Url, string Source, string? Thumb = null);

/// <summary>
/// Game pictures from the web, kept in a folder: the ones stores name for the games you own, Steam's for a game with none
/// of its own (found by its name in Steam's public store search), and SteamGridDB's when you've given Vexel a key of yours.
/// </summary>
public sealed class RemoteArt(string cache, HttpClient? http = null, Func<string?>? steamGridDbKey = null)
{
    private const int MaxBytes = 12 << 20;
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HttpClient _http = http ?? Shared;
    private readonly SemaphoreSlim _few = new(3);

    /// <summary>The first of these that's a picture, downloaded once. Null: none is.</summary>
    public async Task<string?> FetchAsync(IReadOnlyList<string> urls)
    {
        foreach (var url in urls.Where(OwnedGames.IsHttps))
        {
            string name = Path.Combine(cache, "web-" + MacApps.Hash(url));
            foreach (var ext in new[] { ".jpg", ".png", ".webp" }) if (File.Exists(name + ext)) return name + ext;
            if (Missing(name)) continue;
            await _few.WaitAsync();
            try
            {
                if (await BytesAsync(url) is { } b && GameShelf.ImageKind(b) is { } kind)
                {
                    Directory.CreateDirectory(cache);
                    await File.WriteAllBytesAsync(name + ".tmp", b);
                    File.Move(name + ".tmp", name + kind, overwrite: true);
                    return name + kind;
                }
                Miss(name);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException) { } // asked again next time
            finally { _few.Release(); }
        }
        return null;
    }

    /// <summary>A picture's bytes (null: not there, or too big).</summary>
    public async Task<byte[]?> BytesAsync(string url)
    {
        using var r = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!r.IsSuccessStatusCode || r.Content.Headers.ContentLength > MaxBytes) return null;
        await using var s = await r.Content.ReadAsStreamAsync();
        using var m = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buf)) > 0) { m.Write(buf, 0, n); if (m.Length > MaxBytes) return null; }
        return m.ToArray();
    }

    /// <summary>Not there when last asked: not asked again for a month.</summary>
    private static bool Missing(string name) => File.Exists(name + ".none") && DateTime.UtcNow - File.GetLastWriteTimeUtc(name + ".none") < TimeSpan.FromDays(30);
    private void Miss(string name)
    {
        try { Directory.CreateDirectory(cache); File.WriteAllText(name + ".none", ""); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A game's wide picture from Steam, by its exact name. Null: Steam doesn't sell it.</summary>
    public async Task<string?> ByNameAsync(string title)
    {
        string key = Xbox.GameLibrary.NameKey(title);
        if (key.Length == 0) return null;
        string note = Path.Combine(cache, "name-" + MacApps.Hash(key));
        if (Missing(note)) return null;
        try
        {
            string? id = File.Exists(note + ".id") ? await File.ReadAllTextAsync(note + ".id")
                : (await SteamSearchAsync(title)).FirstOrDefault(g => Xbox.GameLibrary.NameKey(g.Name) == key).Id;
            if (id is null) { Miss(note); return null; }
            Directory.CreateDirectory(cache);
            await File.WriteAllTextAsync(note + ".id", id);
            return await FetchAsync(OwnedGames.SteamArt(id));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Games Steam sells with a name like this.</summary>
    public async Task<IReadOnlyList<(string Id, string Name)>> SteamSearchAsync(string title)
    {
        string json = await _http.GetStringAsync("https://store.steampowered.com/api/storesearch/?l=english&cc=US&term=" + Uri.EscapeDataString(title));
        return ParseSteam(json);
    }

    /// <summary>Public for tests.</summary>
    public static IReadOnlyList<(string Id, string Name)> ParseSteam(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<(string, string)>();
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var i in items.EnumerateArray())
                if (i.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && OwnedGames.Text(i, "name") is { } name) list.Add((id.GetRawText(), name));
        return list;
    }

    /// <summary>Pictures to choose from for a game.</summary>
    public async Task<IReadOnlyList<ArtChoice>> ChoicesAsync(string title)
    {
        var list = new List<ArtChoice>();
        async Task Try(Func<Task> t) { try { await t(); } catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { } }
        await Try(async () =>
        {
            string key = Xbox.GameLibrary.NameKey(title);
            foreach (var (id, name) in (await SteamSearchAsync(title)).OrderByDescending(g => Xbox.GameLibrary.NameKey(g.Name) == key).Take(4))
                foreach (var f in new[] { "library_hero.jpg", "header.jpg", "library_600x900.jpg" })
                    list.Add(new($"https://shared.steamstatic.com/store_item_assets/steam/apps/{id}/{f}", "Steam · " + name));
        });
        if (steamGridDbKey?.Invoke() is { Length: > 0 } k)
            await Try(async () =>
            {
                const string api = "https://www.steamgriddb.com/api/v2/";
                using var found = JsonDocument.Parse(await GridAsync(api + "search/autocomplete/" + Uri.EscapeDataString(title), k));
                if (!found.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) return;
                string id = data[0].GetProperty("id").GetRawText();
                foreach (var kind in new[] { "heroes", "grids" })
                {
                    using var doc = JsonDocument.Parse(await GridAsync($"{api}{kind}/game/{id}?types=static&nsfw=false&humor=false", k));
                    if (!doc.RootElement.TryGetProperty("data", out var pics) || pics.ValueKind != JsonValueKind.Array) continue;
                    foreach (var p in pics.EnumerateArray().Take(12))
                        if (OwnedGames.Text(p, "url") is { } url && OwnedGames.IsHttps(url)) list.Add(new(url, "SteamGridDB", OwnedGames.Text(p, "thumb")));
                }
            });
        return list;
    }

    private async Task<string> GridAsync(string url, string key)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new("Bearer", key);
        using var r = await _http.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadAsStringAsync();
    }
}
