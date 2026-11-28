using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XStream.Core.Xbox;

/// <summary>Which new Xbox messages pop up over the game while streaming.</summary>
public enum MessageAlerts { Everyone, Favourites, Off }

/// <summary>One message in a conversation.</summary>
/// <param name="Text">What it says, on one line ("Sent a picture" for something that isn't text).</param>
/// <param name="InviteGame">A game invite: the game's name ("" when the message doesn't say). Null for an ordinary message.</param>
public sealed record ChatMessage(string Id, string ConversationId, string SenderXuid, string Text, DateTimeOffset At, string? InviteGame = null)
{
    public bool IsInvite => InviteGame is not null;
}

/// <summary>A one-to-one conversation in the inbox, with its newest message.</summary>
/// <param name="OtherXuid">The friend at the other end.</param>
/// <param name="Unread">The newest message is theirs and hasn't been read (here, on the console or in the Xbox app).</param>
public sealed record ChatConversation(string Id, string OtherXuid, bool Unread, bool Muted, ChatMessage? Last, DateTimeOffset At);

/// <summary>The inbox's main folder (message requests from people who aren't friends are left out).</summary>
public sealed record ChatInbox(IReadOnlyList<ChatConversation> Conversations, int UnreadCount)
{
    public static readonly ChatInbox Empty = new([], 0);
}

/// <summary>Xbox Live said to slow down (HTTP 429), and how long to wait if it said.</summary>
public sealed class XboxThrottledException(string message, TimeSpan? retryAfter) : XboxApiException(message, 429)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Xbox messages (xblmessaging.xboxlive.com, contract 1): the inbox, a conversation's recent messages, and sending a
/// reply to one friend. Same xboxlive.com sign-in as the Friends page. Contracts from OpenXbox's xbox-webapi-python
/// (providers/message); shapes not confirmed against live replies yet, so parsing is forgiving. Message text never
/// goes into errors or logs: a failure says only which call and the HTTP status.
/// </summary>
public sealed class XboxMessaging(HttpClient http, Func<CancellationToken, Task<(string Authorization, string Xuid)>> token)
{
    public const string Host = "https://xblmessaging.xboxlive.com";
    /// <summary>The service refuses longer messages.</summary>
    public const int MaxLength = 256;

    /// <summary>The signed-in account's xuid (known after the first call).</summary>
    public string? MyXuid => _auth?.Xuid;

    public async Task<ChatInbox> GetInboxAsync(int max = 30, CancellationToken ct = default)
    {
        var (j, me) = await SendAsync(HttpMethod.Get, _ => $"{Host}/network/Xbox/users/me/inbox?maxItems={max}", "1", null, "inbox", ct);
        return ParseInbox(j, me);
    }

    /// <summary>The raw inbox reply (the CLI's --shape, which prints only its structure).</summary>
    public async Task<JsonNode> GetInboxJsonAsync(int max = 30, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, _ => $"{Host}/network/Xbox/users/me/inbox?maxItems={max}", "1", null, "inbox", ct)).Json;

    /// <summary>The raw conversation reply (the CLI's --shape).</summary>
    public async Task<JsonNode> GetConversationJsonAsync(string xuid, int max = 20, CancellationToken ct = default) =>
        (await SendAsync(HttpMethod.Get, _ => $"{Host}/network/Xbox/users/me/conversations/users/xuid({Xuid(xuid)})?maxItems={max}",
            "1", null, "conversation", ct)).Json;

    /// <summary>The conversation with one friend, oldest message first.</summary>
    public async Task<IReadOnlyList<ChatMessage>> GetConversationAsync(string xuid, int max = 20, CancellationToken ct = default)
    {
        var (j, _) = await SendAsync(HttpMethod.Get, _ => $"{Host}/network/Xbox/users/me/conversations/users/xuid({Xuid(xuid)})?maxItems={max}",
            "1", null, "conversation", ct);
        return ParseConversation(j);
    }

    /// <summary>Sends a text message to one friend (cut to <see cref="MaxLength"/> characters).</summary>
    public async Task SendAsync(string xuid, string text, CancellationToken ct = default)
    {
        text = Clip(text.Trim());
        if (text.Length == 0) throw new ArgumentException("Nothing to send", nameof(text));
        var body = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["contentType"] = "text", ["version"] = 0, ["text"] = text }) };
        await SendAsync(HttpMethod.Post, _ => $"{Host}/network/Xbox/users/me/conversations/users/xuid({Xuid(xuid)})", "1", body, "send", ct);
    }

    /// <summary>
    /// Gamertags for xuids that aren't friends (profile.xboxlive.com batch settings, contract 3 as xbox-webapi-python uses). Unknown ones are left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetGamertagsAsync(IEnumerable<string> xuids, CancellationToken ct = default)
    {
        var ids = xuids.Where(x => x.Length > 0).Distinct().Take(100).ToList();
        if (ids.Count == 0) return new Dictionary<string, string>();
        var body = new JsonObject
        {
            ["userIds"] = new JsonArray(ids.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["settings"] = new JsonArray("Gamertag"),
        };
        var (j, _) = await SendAsync(HttpMethod.Post, _ => "https://profile.xboxlive.com/users/batch/profile/settings", "3", body, "profile", ct);
        return ParseGamertags(j);
    }

    /// <summary>Cuts text to what the service takes, without splitting an emoji in half.</summary>
    public static string Clip(string text)
    {
        if (text.Length <= MaxLength) return text;
        int n = MaxLength;
        if (char.IsHighSurrogate(text[n - 1])) n--;
        return text[..n];
    }

    private static string Xuid(string x) => x.All(char.IsAsciiDigit) && x.Length > 0 ? x : throw new ArgumentException("Not an xuid", nameof(x));

    private async Task<(JsonNode Json, string Me)> SendAsync(HttpMethod method, Func<string, string> url, string contract, JsonNode? body,
        string what, CancellationToken ct)
    {
        try { return await Once(await AuthAsync(ct)); }
        catch (XboxApiException ex) when (ex.Status == 401) { _auth = null; return await Once(await AuthAsync(ct)); } // expired: once more

        async Task<(JsonNode, string)> Once((string Authorization, string Xuid, DateTime At) a)
        {
            using var req = new HttpRequestMessage(method, url(a.Xuid));
            req.Headers.TryAddWithoutValidation("Authorization", a.Authorization);
            req.Headers.Add("x-xbl-contract-version", contract);
            req.Headers.Add("Accept", "application/json");
            req.Headers.Add("Accept-Language", "en-US");
            if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            string text = await res.Content.ReadAsStringAsync(ct);
            int code = (int)res.StatusCode;
            if (res.StatusCode == HttpStatusCode.TooManyRequests)
                throw new XboxThrottledException($"Xbox messages ({what}): HTTP 429", RetryAfter(res));
            // The body isn't quoted: it could echo what was sent.
            if (!res.IsSuccessStatusCode) throw new XboxApiException($"Xbox messages ({what}): HTTP {code}", code);
            try { return (JsonNode.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text) ?? new JsonObject(), a.Xuid); }
            catch (JsonException) { return (new JsonObject(), a.Xuid); }
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage res) =>
        res.Headers.RetryAfter is { } r ? r.Delta ?? (r.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;

    // The sign-in, reused for half an hour (as XboxSocial does).
    private (string Authorization, string Xuid, DateTime At)? _auth;

    private async Task<(string, string, DateTime)> AuthAsync(CancellationToken ct)
    {
        if (_auth is { } a && DateTime.UtcNow - a.At < TimeSpan.FromMinutes(30)) return a;
        var (authz, xuid) = await token(ct);
        _auth = (authz, xuid, DateTime.UtcNow);
        return _auth.Value;
    }

    // ---- Parsing ----------------------------------------------------------------------------------------

    /// <summary>The inbox's primary folder, newest first. One-to-one conversations only (group chats aren't shown yet).</summary>
    public static ChatInbox ParseInbox(JsonNode j, string myXuid)
    {
        var primary = j["primary"];
        var list = new List<ChatConversation>();
        foreach (var c in primary?["conversations"]?.AsArray() ?? [])
        {
            if (c is null || Str(c["conversationId"]) is not { } id) continue;
            if (Str(c["type"]) is { } type && !type.Equals("OneToOne", StringComparison.OrdinalIgnoreCase)) continue;
            var others = (c["participants"] as JsonArray ?? []).Select(Str).Where(p => p is not null && p != myXuid).Distinct().ToList();
            if (others.Count != 1) continue;
            var last = c["lastMessage"] is JsonObject lm ? ParseMessage(lm) : null;
            bool read = c["isRead"] is JsonValue r && r.TryGetValue<bool>(out var rb) ? rb : true;
            bool unread = !read && last is not null && last.SenderXuid != myXuid;
            var at = Date(Str(c["timestamp"])) ?? last?.At ?? DateTimeOffset.MinValue;
            list.Add(new ChatConversation(id, others[0]!, unread, c["muted"] is JsonValue m && m.TryGetValue<bool>(out var mb) && mb, last, at));
        }
        list = list.OrderByDescending(c => c.At).ToList();
        return new ChatInbox(list, list.Count(c => c.Unread && !c.Muted));
    }

    /// <summary>A conversation's messages, oldest first, deleted ones left out.</summary>
    public static IReadOnlyList<ChatMessage> ParseConversation(JsonNode j) =>
        (j["messages"] as JsonArray ?? []).OfType<JsonObject>().Select(ParseMessage).Where(m => m is not null).Select(m => m!)
            .OrderBy(m => m.At).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();

    public static ChatMessage? ParseMessage(JsonObject m)
    {
        if (m["isDeleted"] is JsonValue d && d.TryGetValue<bool>(out var del) && del) return null;
        string id = Str(m["messageId"]) ?? "";
        if (id.Length == 0) return null;
        var parts = (m["contentPayload"]?["content"]?["parts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        string type = Str(m["type"]) ?? "";
        // Game invites: not in the documented contract. Anything that calls itself an invite (the message type or a
        // part's content type) is treated as one; the game's name from the fields the console's invites use, if present.
        var invitePart = parts.FirstOrDefault(p => Contains(Str(p["contentType"]), "invite"));
        string? game = null;
        if (invitePart is not null || Contains(type, "invite"))
        {
            var src = invitePart ?? m;
            game = Str(src["titleName"]) ?? Str(src["gameName"]) ?? Str(src["titleText"]) ?? Str(src["title"]?["name"]) ?? "";
        }
        var text = new StringBuilder();
        foreach (var p in parts)
        {
            string kind = Str(p["contentType"])?.ToLowerInvariant() ?? "";
            string? t = kind switch
            {
                "text" => Str(p["text"]),
                "weblink" or "link" => Str(p["text"]) ?? Str(p["url"]) ?? "Sent a link",
                "image" or "gif" => "Sent a picture",
                "voice" or "audio" => "Sent a voice message",
                "video" or "gameclip" => "Sent a video",
                "screenshot" => "Sent a screenshot",
                _ => Str(p["text"]),
            };
            if (t is null) continue;
            if (text.Length > 0) text.Append(' ');
            text.Append(t);
        }
        string line = OneLine(text.ToString());
        if (line.Length == 0) line = game is not null ? "Sent a game invite" : "Sent a message";
        return new ChatMessage(id, Str(m["conversationId"]) ?? "", Str(m["sender"]) ?? "", line,
            Date(Str(m["timestamp"])) ?? DateTimeOffset.MinValue, game);
    }

    public static IReadOnlyDictionary<string, string> ParseGamertags(JsonNode j)
    {
        var names = new Dictionary<string, string>();
        foreach (var u in j["profileUsers"]?.AsArray() ?? [])
        {
            if (u is null || Str(u["id"]) is not { } id) continue;
            var settings = (u["settings"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            string? Get(string key) => settings.Where(s => Str(s["id"]) == key).Select(s => Str(s["value"])).FirstOrDefault();
            if ((Get("ModernGamertag") ?? Get("Gamertag")) is { } tag) names[id] = tag;
        }
        return names;
    }

    /// <summary>
    /// The shape of a reply with what people wrote taken out: keys, and for strings only their length, except short
    /// enum-like fields (type, contentType, folder…) whose value says what kind of thing it is. For the supervised live test.
    /// </summary>
    public static JsonNode? Shape(JsonNode? n, string key = "") => n switch
    {
        JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Shape(kv.Value, kv.Key)))),
        JsonArray a => new JsonArray(a.Take(30).Select(x => Shape(x, key)).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var s) => KindKeys.Contains(key) && s.Length <= 40 ? s : $"string({s.Length})",
        JsonValue v => v.DeepClone(),
        _ => null,
    };

    private static readonly HashSet<string> KindKeys = new(StringComparer.OrdinalIgnoreCase)
        { "type", "contentType", "conversationType", "folder", "networkId", "horizonType", "id" };

    private static bool Contains(string? s, string what) => s is not null && s.Contains(what, StringComparison.OrdinalIgnoreCase);

    /// <summary>Line breaks and runs of spaces become single spaces (the stream shows one line).</summary>
    public static string OneLine(string s) => string.Join(' ', s.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length > 0 ? s : null)
        : n is JsonValue num ? num.ToString() : null;

    private static DateTimeOffset? Date(string? s) =>
        s is not null && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? d : null;
}

/// <summary>
/// Spots new messages between looks at the inbox. The first look only records what's there (nothing older pops up);
/// after that each conversation's newest message is reported once, if it's from the friend and newer than the
/// start. Only the newest message of each conversation is in the inbox, so two sent between looks pop up as one.
/// </summary>
public sealed class MessageTracker(DateTimeOffset since)
{
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private bool _started;

    /// <summary>New messages from friends since the last look, oldest first.</summary>
    public IReadOnlyList<(ChatConversation Conversation, ChatMessage Message)> Update(ChatInbox inbox, string myXuid)
    {
        var fresh = new List<(ChatConversation, ChatMessage)>();
        foreach (var c in inbox.Conversations)
        {
            if (c.Last is not { } m || !_seen.Add(m.Id)) continue;
            if (!_started || m.SenderXuid == myXuid || m.SenderXuid.Length == 0 || c.Muted) continue;
            if (m.At != DateTimeOffset.MinValue && m.At < since) continue; // an old one come back into view
            fresh.Add((c, m));
        }
        _started = true;
        return fresh.OrderBy(f => f.Item2.At).ToList();
    }

    /// <summary>Whether to pop one up: the setting, and for Favourites only, whether the sender is one.</summary>
    public static bool Alert(MessageAlerts setting, bool favourite) => setting switch
    {
        MessageAlerts.Everyone => true,
        MessageAlerts.Favourites => favourite,
        _ => false,
    };
}

/// <summary>
/// Looks at the inbox about every 30 s, backing off after failures (doubling to 5 minutes, longer if Xbox Live asks
/// with Retry-After). Xbox Live allows a user roughly 10 calls in 15 s per service, so this stays far inside it.
/// </summary>
public sealed class MessagePoller
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    /// <summary>How long to wait before the next look, after <paramref name="failures"/> failures in a row.</summary>
    public static TimeSpan Next(int failures, TimeSpan? retryAfter = null, TimeSpan? every = null)
    {
        var baseline = every ?? Interval;
        var wait = failures <= 0 ? baseline : TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, baseline.Ticks << Math.Min(failures, 10)));
        if (retryAfter is { } r && r > wait) wait = r > TimeSpan.FromMinutes(30) ? TimeSpan.FromMinutes(30) : r;
        return wait;
    }

    /// <summary>
    /// Runs until cancelled: <paramref name="look"/> (false: skipped this time, e.g. alerts off), then waits.
    /// <paramref name="delay"/> and <paramref name="every"/> are for tests. A look can be asked for early with <see cref="Poke"/>.
    /// </summary>
    public async Task RunAsync(Func<CancellationToken, Task> look, Action<Exception, int>? failed, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? every = null, TimeSpan? first = null)
    {
        delay ??= Task.Delay;
        int failures = 0;
        var wait = first ?? TimeSpan.Zero;
        while (!ct.IsCancellationRequested)
        {
            if (wait > TimeSpan.Zero)
            {
                using var early = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (this) _poke = early;
                try { await delay(wait, early.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { } // poked
                finally { lock (this) _poke = null; }
            }
            if (ct.IsCancellationRequested) return;
            TimeSpan? retry = null;
            try { await look(ct); failures = 0; _throttled = false; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                failures++;
                retry = (ex as XboxThrottledException)?.RetryAfter;
                _throttled = ex is XboxThrottledException;
                failed?.Invoke(ex, failures);
            }
            wait = Next(failures, retry, every);
            LastWait = wait;
        }
    }

    private CancellationTokenSource? _poke;
    private volatile bool _throttled;

    /// <summary>The wait chosen after the last look (tests).</summary>
    public TimeSpan LastWait { get; private set; }

    /// <summary>Look now instead of at the next interval (the Messages panel was opened). Ignored while Xbox Live has asked to slow down.</summary>
    public void Poke()
    {
        if (_throttled) return;
        lock (this) try { _poke?.Cancel(); } catch (ObjectDisposedException) { }
    }
}

/// <summary>
/// Names (and whether they're favourites) for the people in the inbox: from the friends list, refreshed every ten
/// minutes, and the profile service for anyone else. Best effort: an xuid with no name yet is "Someone".
/// </summary>
public sealed class MessageContacts(XboxSocial social, XboxMessaging messaging, string locale)
{
    private readonly Dictionary<string, (string Name, bool Favourite)> _known = new(StringComparer.Ordinal);
    private DateTime _friendsAt = DateTime.MinValue;
    private readonly HashSet<string> _askedFor = new(StringComparer.Ordinal);

    public (string Name, bool Favourite) Get(string xuid)
    {
        lock (_known) return _known.TryGetValue(xuid, out var k) ? k : ("Someone", false);
    }

    /// <summary>Learn the names of everyone in the inbox (a friends-list call at most every ten minutes, a profile call for strangers).</summary>
    public async Task ResolveAsync(ChatInbox inbox, CancellationToken ct = default)
    {
        if (DateTime.UtcNow - _friendsAt > TimeSpan.FromMinutes(10))
        {
            _friendsAt = DateTime.UtcNow;
            try
            {
                var friends = await social.GetFriendsAsync(locale, ct);
                lock (_known) foreach (var f in friends) if (f.Xuid.Length > 0) _known[f.Xuid] = (f.Gamertag, f.IsFavorite);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _friendsAt = DateTime.UtcNow - TimeSpan.FromMinutes(8); } // again in 2 min
        }
        List<string> missing;
        lock (_known) missing = inbox.Conversations.Select(c => c.OtherXuid).Where(x => !_known.ContainsKey(x) && _askedFor.Add(x)).Distinct().ToList();
        if (missing.Count == 0) return;
        try
        {
            var names = await messaging.GetGamertagsAsync(missing, ct);
            lock (_known) foreach (var (x, n) in names) _known[x] = (n, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { lock (_known) foreach (var x in missing) _askedFor.Remove(x); }
    }

    /// <summary>For tests and the CLI: a name known without asking.</summary>
    public void Add(string xuid, string name, bool favourite = false) { lock (_known) _known[xuid] = (name, favourite); }
}
