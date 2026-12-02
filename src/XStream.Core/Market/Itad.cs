using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XStream.Core.Market;

// ---- What IsThereAnyDeal's API returns (https://docs.isthereanydeal.com, API 2) ----

public sealed record ItadMoney(
    [property: JsonPropertyName("amount")] decimal Amount,
    [property: JsonPropertyName("currency")] string Currency);

public sealed record ItadNamed(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record ItadAssets(
    [property: JsonPropertyName("boxart")] string? Boxart = null,
    [property: JsonPropertyName("banner300")] string? Banner300 = null,
    [property: JsonPropertyName("banner400")] string? Banner400 = null,
    [property: JsonPropertyName("banner600")] string? Banner600 = null);

/// <summary>One shop's price for a game. <see cref="Url"/> is IsThereAnyDeal's own link to the shop, used as given.</summary>
public sealed record ItadDeal(
    [property: JsonPropertyName("shop")] ItadNamed Shop,
    [property: JsonPropertyName("price")] ItadMoney Price,
    [property: JsonPropertyName("regular")] ItadMoney Regular,
    [property: JsonPropertyName("cut")] int Cut,
    [property: JsonPropertyName("voucher")] string? Voucher,
    [property: JsonPropertyName("drm")] IReadOnlyList<ItadNamed>? Drm,
    [property: JsonPropertyName("platforms")] IReadOnlyList<ItadNamed>? Platforms,
    [property: JsonPropertyName("expiry")] DateTimeOffset? Expiry,
    [property: JsonPropertyName("url")] string Url);

public sealed record ItadHistoryLow([property: JsonPropertyName("all")] ItadMoney? All);

public sealed record ItadPrices(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("historyLow")] ItadHistoryLow? HistoryLow,
    [property: JsonPropertyName("deals")] IReadOnlyList<ItadDeal> Deals);

public sealed record ItadGame(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("mature")] bool Mature,
    [property: JsonPropertyName("assets")] ItadAssets? Assets);

public sealed record ItadListedDeal(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("slug")] string? Slug,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("mature")] bool Mature,
    [property: JsonPropertyName("assets")] ItadAssets? Assets,
    [property: JsonPropertyName("deal")] ItadDeal Deal);

public sealed record ItadDealsPage(
    [property: JsonPropertyName("nextOffset")] int NextOffset,
    [property: JsonPropertyName("hasMore")] bool HasMore,
    [property: JsonPropertyName("list")] IReadOnlyList<ItadListedDeal> List);

public sealed record ItadReview(
    [property: JsonPropertyName("score")] int? Score,
    [property: JsonPropertyName("source")] string Source);

public sealed record ItadInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("assets")] ItadAssets? Assets,
    [property: JsonPropertyName("appid")] int? SteamAppId,
    [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags,
    [property: JsonPropertyName("releaseDate")] string? ReleaseDate,
    [property: JsonPropertyName("developers")] IReadOnlyList<ItadNamed>? Developers,
    [property: JsonPropertyName("reviews")] IReadOnlyList<ItadReview>? Reviews,
    [property: JsonPropertyName("urls")] Dictionary<string, string>? Urls);

public sealed record ItadShop(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("deals")] int Deals);

/// <summary>
/// Game prices across the PC stores, from the IsThereAnyDeal API: today's best deals, search, every shop's current price
/// for a game with its all-time low, and a game's details (its Steam app id among them). Answers are kept on disk for a
/// while (<see cref="Fresh"/>): every copy of Vexel shares the one API key and its rate limit, and prices don't change
/// by the minute. Throws <see cref="MarketException"/> with a plain reason when it can't answer.
/// </summary>
public sealed class Itad(string key, string cacheDir, HttpClient? http = null)
{
    private const string Api = "https://api.isthereanydeal.com";
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);
    /// <summary>Busy or offline: the last answer will do, if it's no older than this.</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromHours(12);
    private static readonly TimeSpan ShopsFresh = TimeSpan.FromDays(1);
    private readonly HttpClient _http = http ?? DefaultClient;
    private static readonly HttpClient DefaultClient = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The shops IsThereAnyDeal follows in this country.</summary>
    public Task<IReadOnlyList<ItadShop>> ShopsAsync(string country, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<ItadShop>>($"/service/shops/v1?country={country}", ShopsFresh, ct, keyed: false);

    /// <summary>Today's deals, biggest saving first (or by <paramref name="sort"/>, as on IsThereAnyDeal's own deals page).</summary>
    public Task<ItadDealsPage> DealsAsync(string country, IEnumerable<int> shops, int offset = 0, int limit = 60, string sort = "-cut", CancellationToken ct = default) =>
        DealsAsync(country, shops, new DealsFilter(), offset, limit, sort, ct);

    /// <summary>Deals matching <paramref name="filter"/> (games only): the body form of /deals/v2.</summary>
    public async Task<ItadDealsPage> DealsAsync(string country, IEnumerable<int> shops, DealsFilter filter, int offset = 0, int limit = 60, string sort = "-cut", CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["country"] = country, ["offset"] = offset, ["limit"] = limit, ["sort"] = sort,
            ["shops"] = shops.ToList(), ["filter"] = filter.ToJson(),
        };
        string json = JsonSerializer.Serialize(body);
        string cacheKey = "/deals/v2|" + json;
        if (Cached<ItadDealsPage>(cacheKey, Fresh) is { } hit) return hit;
        using var req = new HttpRequestMessage(HttpMethod.Post, Api + "/deals/v2") { Content = JsonBody(json) };
        ItadDealsPage result;
        try { result = await SendAsync<ItadDealsPage>(req, ct); }
        catch (MarketException) when (Cached<ItadDealsPage>(cacheKey, Stale) is { } old) { return old; }
        Save(cacheKey, result);
        return result;
    }

    public Task<IReadOnlyList<ItadGame>> SearchAsync(string title, int results = 30, CancellationToken ct = default) =>
        GetAsync<IReadOnlyList<ItadGame>>($"/games/search/v1?title={Uri.EscapeDataString(title)}&results={results}", Fresh, ct);

    public Task<ItadInfo> InfoAsync(string id, CancellationToken ct = default) =>
        GetAsync<ItadInfo>($"/games/info/v2?id={Uri.EscapeDataString(id)}", TimeSpan.FromDays(1), ct);

    /// <summary>Every shop's current price for these games (vouchers allowed: they're the shop's own codes, shown).</summary>
    public async Task<IReadOnlyList<ItadPrices>> PricesAsync(IReadOnlyList<string> ids, string country, IEnumerable<int> shops, CancellationToken ct = default)
    {
        string path = $"/games/prices/v3?country={country}&vouchers=true&shops={string.Join(',', shops)}";
        string cacheKey = path + "|" + string.Join(',', ids);
        if (Cached<IReadOnlyList<ItadPrices>>(cacheKey, Fresh) is { } hit) return hit;
        using var req = new HttpRequestMessage(HttpMethod.Post, Api + path) { Content = JsonBody(JsonSerializer.Serialize(ids)) };
        var result = await SendAsync<IReadOnlyList<ItadPrices>>(req, ct);
        Save(cacheKey, result);
        return result;
    }

    /// <summary>Plain "application/json": with .NET's usual "; charset=utf-8" the deals list ignores the whole body (and answers 400).</summary>
    private static ByteArrayContent JsonBody(string json)
    {
        var c = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(json));
        c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        return c;
    }

    private async Task<T> GetAsync<T>(string path, TimeSpan fresh, CancellationToken ct, bool keyed = true)
    {
        if (Cached<T>(path, fresh) is { } hit) return hit;
        using var req = new HttpRequestMessage(HttpMethod.Get, Api + path);
        T result;
        try { result = await SendAsync<T>(req, ct, keyed); }
        catch (MarketException) when (Cached<T>(path, Stale) is { } old) { return old; }
        Save(path, result);
        return result;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage req, CancellationToken ct, bool keyed = true)
    {
        if (keyed) req.Headers.Add("ITAD-API-Key", key);
        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        { throw new MarketException("Couldn't reach the price service. Check the connection and try again.", e); }
        using (resp)
        {
            if ((int)resp.StatusCode == 429) throw new MarketException("The price service is busy right now. Try again in a few minutes.");
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new MarketException("The price service didn't accept Vexel's key.");
            if (!resp.IsSuccessStatusCode) throw new MarketException($"The price service answered {(int)resp.StatusCode}.");
            try { return await resp.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new MarketException("The price service sent nothing back."); }
            catch (JsonException e) { throw new MarketException("The price service's answer couldn't be read.", e); }
        }
    }

    // ---- The disk cache: one file per question ----

    private string FileFor(string key) =>
        Path.Combine(cacheDir, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..24] + ".json");

    private T? Cached<T>(string key, TimeSpan fresh)
    {
        try
        {
            var f = FileFor(key);
            if (!File.Exists(f) || DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > fresh) return default;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(f), Json);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return default; }
    }

    private void Save<T>(string key, T value)
    {
        try
        {
            Directory.CreateDirectory(cacheDir);
            var f = FileFor(key);
            File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(value, Json));
            File.Move(f + ".tmp", f, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// What a deals list is narrowed to (IsThereAnyDeal's deal filters). Prices are in the country's currency; ratings are
/// Steam's. Always games only (no DLC, packages or software).
/// </summary>
public sealed record DealsFilter(
    decimal? PriceMax = null,
    int? CutMin = null,
    bool HistoricalLow = false,
    IReadOnlyList<string>? Tags = null,
    int? SteamPercMin = null,
    int? SteamCountMin = null,
    int? ReleaseDays = null,
    int? ExpiryHours = null,
    IReadOnlyList<int>? Platforms = null)
{
    /// <summary>Both at once: the stricter of each (both lists of tags must match).</summary>
    public DealsFilter And(DealsFilter o) => new(
        Min(PriceMax, o.PriceMax), Max(CutMin, o.CutMin), HistoricalLow || o.HistoricalLow,
        Tags is null ? o.Tags : o.Tags is null ? Tags : [.. Tags.Union(o.Tags)],
        Max(SteamPercMin, o.SteamPercMin), Max(SteamCountMin, o.SteamCountMin),
        MinInt(ReleaseDays, o.ReleaseDays), MinInt(ExpiryHours, o.ExpiryHours), Platforms ?? o.Platforms);

    private static decimal? Min(decimal? a, decimal? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);
    private static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
    private static int? MinInt(int? a, int? b) => a is null ? b : b is null ? a : Math.Min(a.Value, b.Value);

    /// <summary>The filter object /deals/v2 takes. Public for tests.</summary>
    public Dictionary<string, object> ToJson()
    {
        var f = new Dictionary<string, object> { ["type"] = new[] { 1 } };
        if (PriceMax is { } p) f["price"] = new Dictionary<string, object?> { ["min"] = null, ["max"] = p };
        if (CutMin is { } c) f["cut"] = new Dictionary<string, object?> { ["min"] = c, ["max"] = 100 };
        if (HistoricalLow) f["flag"] = "H";
        if (Tags is { Count: > 0 } t) f["tags"] = t;
        if (SteamPercMin is { } sp) f["steamPerc"] = new Dictionary<string, object?> { ["min"] = sp, ["max"] = 100 };
        if (SteamCountMin is { } sc) f["steamCount"] = new Dictionary<string, object?> { ["min"] = sc, ["max"] = null };
        if (ReleaseDays is { } rd) f["releaseDays"] = rd;
        if (ExpiryHours is { } eh) f["expiry"] = eh;
        if (Platforms is { Count: > 0 } pl) f["platform"] = pl;
        return f;
    }
}

public sealed class MarketException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Prices for people: "£12.49", "$9.99", "R$29.90", "49.00 zł", in the currency the shop charges. Vexel runs without
/// .NET's culture data (InvariantGlobalization), so the symbols are its own list.
/// </summary>
public static class Money
{
    /// <summary>Symbol, whether it goes after the number, and decimal places.</summary>
    private static readonly Dictionary<string, (string Symbol, bool After, int Decimals)> Currencies = new()
    {
        ["USD"] = ("$", false, 2), ["GBP"] = ("£", false, 2), ["EUR"] = ("€", false, 2), ["CAD"] = ("CA$", false, 2),
        ["AUD"] = ("A$", false, 2), ["NZD"] = ("NZ$", false, 2), ["JPY"] = ("¥", false, 0), ["CNY"] = ("CN¥", false, 2),
        ["KRW"] = ("₩", false, 0), ["INR"] = ("₹", false, 2), ["BRL"] = ("R$", false, 2), ["MXN"] = ("MX$", false, 2),
        ["HKD"] = ("HK$", false, 2), ["SGD"] = ("S$", false, 2), ["ZAR"] = ("R", false, 2), ["TRY"] = ("₺", false, 2),
        ["RUB"] = ("₽", true, 2), ["UAH"] = ("₴", true, 2), ["PLN"] = ("zł", true, 2), ["CHF"] = ("CHF", true, 2),
        ["SEK"] = ("kr", true, 2), ["NOK"] = ("kr", true, 2), ["DKK"] = ("kr", true, 2), ["CZK"] = ("Kč", true, 2),
        ["HUF"] = ("Ft", true, 0), ["ARS"] = ("ARS$", false, 2), ["CLP"] = ("CLP$", false, 0), ["COP"] = ("COL$", false, 0),
        ["PEN"] = ("S/", false, 2), ["ILS"] = ("₪", false, 2), ["THB"] = ("฿", false, 2), ["IDR"] = ("Rp", false, 0),
        ["PHP"] = ("₱", false, 2), ["MYR"] = ("RM", false, 2), ["TWD"] = ("NT$", false, 0), ["VND"] = ("₫", true, 0),
        ["KZT"] = ("₸", true, 0), ["SAR"] = ("SAR", true, 2), ["AED"] = ("AED", true, 2),
    };

    public static string Format(decimal amount, string currency)
    {
        if (amount == 0) return "Free";
        if (!Currencies.TryGetValue(currency.ToUpperInvariant(), out var c))
            return $"{amount.ToString("#,0.00", CultureInfo.InvariantCulture)} {currency}";
        string number = amount.ToString(c.Decimals == 0 ? "#,0" : "#,0.00", CultureInfo.InvariantCulture);
        return c.After ? $"{number} {c.Symbol}" : c.Symbol + number;
    }

    public static string Format(ItadMoney m) => Format(m.Amount, m.Currency);

    /// <summary>A round amount for labels: "£10", "10 zł"; with no currency known yet, just "10".</summary>
    public static string Whole(decimal amount, string? currency)
    {
        string n = amount.ToString("#,0", CultureInfo.InvariantCulture);
        if (currency is null || !Currencies.TryGetValue(currency.ToUpperInvariant(), out var c)) return n;
        return c.After ? $"{n} {c.Symbol}" : c.Symbol + n;
    }
}

/// <summary>
/// The country prices are asked for (ISO 3166 two letters): the system's own region setting (Windows' region, macOS's
/// AppleLocale, Linux's LC_MONETARY / LANG), else <paramref name="fallbackLocale"/>'s ("en-GB" → GB), else US.
/// </summary>
public static partial class StoreCountry
{
    public static string Detect(string? fallbackLocale = null)
    {
        string? found = null;
        try
        {
            if (OperatingSystem.IsWindows()) found = WindowsGeo();
            else if (OperatingSystem.IsMacOS())
                found = FromLocale(Handheld.HostShell.Run("defaults", ["read", "-g", "AppleLocale"], 3000) is { Code: 0 } r ? r.Output : null);
            else
                foreach (var v in new[] { "LC_ALL", "LC_MONETARY", "LANG" })
                    if ((found = FromLocale(Environment.GetEnvironmentVariable(v))) is not null) break;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { }
        return found ?? FromLocale(fallbackLocale) ?? "US";
    }

    /// <summary>"en_GB.UTF-8", "en-GB", "de_DE@euro", "en_GB@currency=EUR" → the region. Public for tests.</summary>
    public static string? FromLocale(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return null;
        var m = LocaleRegion().Match(locale.Trim());
        return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[A-Za-z]{2,3}(?:[-_][A-Za-z]{4})?[-_]([A-Za-z]{2})(?:$|[.@\s])")]
    private static partial System.Text.RegularExpressions.Regex LocaleRegion();

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetUserDefaultGeoName(char[] name, int count);

    private static string? WindowsGeo()
    {
        var buf = new char[16];
        int n = GetUserDefaultGeoName(buf, buf.Length);
        if (n <= 1) return null;
        string geo = new string(buf, 0, n - 1);
        return geo.Length == 2 && geo.All(char.IsLetter) ? geo.ToUpperInvariant() : null;
    }
}

/// <summary>The key Vexel uses for IsThereAnyDeal: your own (Settings), else XSTREAM_ITAD_KEY, else the one built in.</summary>
public static class MarketKey
{
    public static string? Resolve(string? yours)
    {
        if (!string.IsNullOrWhiteSpace(yours)) return yours.Trim();
        if (Environment.GetEnvironmentVariable("XSTREAM_ITAD_KEY") is { Length: > 0 } env) return env.Trim();
        return BuiltIn;
    }

    /// <summary>The release build's key (written to Market/itad.key from the ITAD_API_KEY secret, and embedded).</summary>
    public static string? BuiltIn { get; } = ReadBuiltIn();

    private static string? ReadBuiltIn()
    {
        try
        {
            using var s = typeof(MarketKey).Assembly.GetManifestResourceStream("XStream.Core.Market.itad.key");
            if (s is null) return null;
            var text = new StreamReader(s).ReadToEnd().Trim();
            return text.Length > 0 ? text : null;
        }
        catch (IOException) { return null; }
    }
}
