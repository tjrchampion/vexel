using System.Text.Json;

namespace XStream.Core.Market;

/// <summary>When to say a wishlisted game's price has come down.</summary>
public enum PriceAlert { AnyDrop, Half, ThreeQuarters, LowestEver, Off }

/// <summary>A game on the wishlist. Prices are what was last seen, in <see cref="Currency"/>.</summary>
public sealed class WishedGame
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Art { get; set; }
    public PriceAlert Alert { get; set; }
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    /// <summary>The price last told about (null: none since it was last at full price).</summary>
    public decimal? Told { get; set; }
    public DateTimeOffset Added { get; set; }
}

/// <summary>
/// The games you're waiting for (~/.xstream/wishlist.json), kept only on this computer. Prices are looked at every six
/// hours, all of them in one question to IsThereAnyDeal, and not at all while the list is empty.
/// </summary>
public sealed class Wishlist
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(6);
    public const int Max = 200;
    private readonly string _file;
    private readonly Saved _saved;

    public Wishlist(string? file = null)
    {
        _file = file ?? Path.Combine(Config.AppPaths.Root, "wishlist.json");
        _saved = Load(_file);
    }

    public event Action? Changed;
    public IReadOnlyList<WishedGame> Games => _saved.Games;
    public WishedGame? Find(string id) => _saved.Games.FirstOrDefault(g => g.Id == id);
    public DateTimeOffset CheckedAt => _saved.CheckedAt;
    public bool Due(DateTimeOffset now) => _saved.Games.Any(g => g.Alert != PriceAlert.Off) && now - _saved.CheckedAt >= Every;

    /// <summary>False: it's full.</summary>
    public bool Add(string id, string title, string? art, ItadMoney? price, DateTimeOffset now)
    {
        if (Find(id) is not null) return true;
        if (_saved.Games.Count >= Max) return false;
        // What it costs now isn't news; a drop from here is.
        _saved.Games.Add(new WishedGame { Id = id, Title = title, Art = art, Price = price?.Amount, Currency = price?.Currency, Told = price?.Amount, Added = now });
        Save();
        return true;
    }

    public void Remove(string id) { if (_saved.Games.RemoveAll(g => g.Id == id) > 0) Save(); }
    public void SetAlert(string id, PriceAlert a) { if (Find(id) is { } g && g.Alert != a) { g.Alert = a; Save(); } }

    public static string Name(PriceAlert a) => a switch
    {
        PriceAlert.Half => "At half price", PriceAlert.ThreeQuarters => "At 75% off", PriceAlert.LowestEver => "At its lowest ever", PriceAlert.Off => "Never", _ => "When it drops",
    };

    /// <summary>New prices for the list: what there is to tell. <paramref name="low"/>: the lowest it's ever been.</summary>
    public IReadOnlyList<(WishedGame Game, ItadDeal Deal)> Checked(IEnumerable<(string Id, ItadDeal? Best, ItadMoney? Low)> prices, DateTimeOffset now)
    {
        var news = new List<(WishedGame, ItadDeal)>();
        foreach (var (id, best, low) in prices)
        {
            if (Find(id) is not { } g || best is null) continue;
            if (g.Currency != best.Price.Currency) { g.Told = null; g.Price = null; } // moved country: the old numbers mean nothing
            bool first = g.Price is null && g.Told is null;
            // Back at full price: the next sale is news again.
            if (best.Cut == 0) g.Told = null;
            bool wanted = g.Alert switch
            {
                PriceAlert.AnyDrop => best.Cut > 0,
                PriceAlert.Half => best.Cut >= 50,
                PriceAlert.ThreeQuarters => best.Cut >= 75,
                PriceAlert.LowestEver => best.Cut > 0 && low is not null && low.Currency == best.Price.Currency && best.Price.Amount <= low.Amount,
                _ => false,
            };
            if (wanted && (g.Told is null || best.Price.Amount < g.Told))
            {
                if (!first || g.Alert != PriceAlert.AnyDrop) news.Add((g, best));
                g.Told = best.Price.Amount;
            }
            (g.Price, g.Currency) = (best.Price.Amount, best.Price.Currency);
        }
        _saved.CheckedAt = now;
        Save();
        return news;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_saved));
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Changed?.Invoke();
    }

    private static Saved Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is { } s)
                return new Saved { CheckedAt = s.CheckedAt, Games = (s.Games ?? []).Where(g => g is { Id.Length: > 0 }).ToList() };
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            try { File.Copy(file, file + ".bad", overwrite: true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
        return new Saved();
    }

    private sealed class Saved
    {
        public DateTimeOffset CheckedAt { get; set; }
        public List<WishedGame> Games { get; set; } = [];
    }
}

/// <summary>
/// Your Steam wishlist, as Steam shows it to anyone (it must be public): the account is the one Steam on this computer
/// last signed in with. Only looked at when you ask.
/// </summary>
public static class SteamWishlist
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>The Steam account last used on this computer (its public id). Null: Steam isn't here, or nobody's signed in.</summary>
    public static string? Account(IReadOnlyList<string> steamRoots)
    {
        foreach (var root in steamRoots)
            if (Local.TextVdf.Load(Path.Combine(root, "config", "loginusers.vdf"))?.Child("users") is { } users)
                return users.Children.OrderByDescending(u => (u.Node["MostRecent"] ?? u.Node["mostrecent"]) == "1").ThenByDescending(u => u.Node.Long("Timestamp") ?? 0)
                    .Select(u => u.Key).FirstOrDefault(k => k.Length == 17 && k.All(char.IsAsciiDigit));
        return null;
    }

    /// <summary>The games on it, as IsThereAnyDeal's ids and Steam's names.</summary>
    public static async Task<IReadOnlyList<(string Id, string Title)>> ReadAsync(string account, HttpClient? http = null)
    {
        http ??= Http;
        try
        {
            var apps = Apps(await http.GetStringAsync("https://api.steampowered.com/IWishlistService/GetWishlist/v1?steamid=" + account)).Take(Wishlist.Max).ToList();
            if (apps.Count == 0) throw new MarketException("Steam shows no wishlist. It has to be public: Steam › your profile › Edit profile › Privacy settings.");
            var names = new Dictionary<int, string>();
            foreach (var some in apps.Chunk(50))
            {
                string ask = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["ids"] = some.Select(a => new Dictionary<string, int> { ["appid"] = a }).ToList(),
                    ["context"] = new Dictionary<string, string> { ["language"] = "english", ["country_code"] = "US" },
                });
                foreach (var (id, name) in Names(await http.GetStringAsync("https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Uri.EscapeDataString(ask)))) names[id] = name;
            }
            var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(names.Keys.Select(a => "app/" + a).ToList()));
            body.Headers.ContentType = new("application/json");
            using var r = await http.PostAsync("https://api.isthereanydeal.com/lookup/id/shop/61/v1", body);
            r.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            return apps.Where(names.ContainsKey).Select(a => (Id: doc.RootElement.TryGetProperty("app/" + a, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null, Title: names[a]))
                .Where(x => x.Id is not null).Select(x => (x.Id!, x.Title)).ToList();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { throw new MarketException("Couldn't reach Steam. Check the connection and try again.", e); }
    }

    /// <summary>In the order you want them. Public for tests.</summary>
    public static IEnumerable<int> Apps(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var r) || !r.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        return items.EnumerateArray().Where(i => i.TryGetProperty("appid", out _)).Select(i => (App: i.GetProperty("appid").GetInt32(), P: i.TryGetProperty("priority", out var p) && p.TryGetInt32(out int n) && n > 0 ? n : int.MaxValue))
            .OrderBy(x => x.P).Select(x => x.App).ToList();
    }

    /// <summary>Public for tests.</summary>
    public static IReadOnlyList<(int Id, string Name)> Names(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var r) || !r.TryGetProperty("store_items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        return items.EnumerateArray().Where(i => i.TryGetProperty("appid", out _) && i.TryGetProperty("name", out _)).Select(i => (i.GetProperty("appid").GetInt32(), i.GetProperty("name").GetString() ?? "")).Where(x => x.Item2.Length > 0).ToList();
    }
}
