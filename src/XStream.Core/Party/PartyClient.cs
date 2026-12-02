using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XStream.Core.Party;

/// <summary>What friends send each other (encrypted): "hi" (your name), "invite" (to a stream), "reply" (the code that gets
/// two routers talking), "decline".</summary>
public sealed record PartyMessage(
    [property: JsonPropertyName("k")] string Kind,
    [property: JsonPropertyName("n")] string Name = "",
    [property: JsonPropertyName("c")] string Code = "",
    [property: JsonPropertyName("g")] string Game = "",
    [property: JsonPropertyName("i")] string MessageId = "",
    [property: JsonPropertyName("t")] long SentAt = 0);

/// <summary>
/// The connection to the party server: stays connected (retrying, further apart each time), tells friends you're there
/// and carries encrypted messages. Only messages from friends, that really are from them, recent and new, come through.
/// Events are on a background thread.
/// </summary>
public sealed class PartyClient(Uri server, PartyIdentity me, Func<IReadOnlyCollection<string>> friends, Action<string>? log = null) : IAsyncDisposable
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Dictionary<string, PartyPeer> _online = [];
    private readonly Dictionary<string, DateTimeOffset> _seen = [];
    private ClientWebSocket? _ws;
    private Task? _run;

    private sealed record Frame(
        [property: JsonPropertyName("t")] string T,
        [property: JsonPropertyName("nonce")] byte[]? Nonce = null, [property: JsonPropertyName("key")] byte[]? Key = null,
        [property: JsonPropertyName("dh")] byte[]? Dh = null, [property: JsonPropertyName("dhSig")] byte[]? DhSig = null,
        [property: JsonPropertyName("sig")] byte[]? Sig = null, [property: JsonPropertyName("ids")] string[]? Ids = null,
        [property: JsonPropertyName("id")] string? Id = null, [property: JsonPropertyName("to")] string? To = null,
        [property: JsonPropertyName("from")] string? From = null, [property: JsonPropertyName("data")] byte[]? Data = null);

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public event Action<bool>? ConnectedChanged;
    public event Action<string, bool>? FriendOnline;
    /// <summary>Someone who has your code would like to be friends.</summary>
    public event Action<string>? Requested;
    public event Action<string, PartyMessage>? Received;

    public bool Connected { get; private set; }
    public bool IsOnline(string id) { lock (_online) return _online.ContainsKey(id); }

    /// <summary>Only a secure connection, except to this computer (testing).</summary>
    public static Uri? ParseServer(string? text) =>
        Uri.TryCreate((text ?? "").Trim(), UriKind.Absolute, out var u) && (u.Scheme == "wss" || u.Scheme == "ws" && u.IsLoopback)
            ? u.AbsolutePath is "" or "/" ? new Uri(u, "/party") : u : null;

    public void Start() => _run ??= Task.Run(RunAsync);

    private async Task RunAsync()
    {
        int wait = 2;
        while (!_stop.IsCancellationRequested)
        {
            var began = DateTimeOffset.UtcNow;
            try { await SessionAsync(_stop.Token); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception e) when (e is WebSocketException or IOException or JsonException or OperationCanceledException or System.Net.Http.HttpRequestException or InvalidOperationException)
            { log?.Invoke("Party server: " + e.Message); }
            Gone();
            if (DateTimeOffset.UtcNow - began > TimeSpan.FromMinutes(1)) wait = 2;
            try { await Task.Delay(TimeSpan.FromSeconds(wait + Random.Shared.NextDouble() * wait), _stop.Token); } catch (OperationCanceledException) { }
            wait = Math.Min(wait * 2, 120);
        }
    }

    private async Task SessionAsync(CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            t.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(server, t.Token);
            var hello = await ReadAsync(ws, t.Token);
            if (hello?.T != "hello" || hello.Nonce is not { Length: 32 }) throw new IOException("not a party server");
            await WriteAsync(ws, new Frame("auth", Key: me.Key, Dh: me.Dh, DhSig: me.DhSig, Sig: me.SignAuth(server.Authority.ToLowerInvariant(), hello.Nonce)), t.Token);
            if ((await ReadAsync(ws, t.Token))?.T != "ok") throw new IOException("the server refused the sign-in");
        }
        _ws = ws;
        await WriteAsync(ws, Allow(), ct);
        Connected = true;
        ConnectedChanged?.Invoke(true);
        while (await ReadAsync(ws, ct) is { } f) Handle(f);
    }

    private Frame Allow() => new("allow", Ids: [.. friends()]);

    private void Handle(Frame f)
    {
        switch (f.T)
        {
            case "on" when f.Id is { } id && friends().Contains(id) && PartyPeer.Verify(id, f.Key, f.Dh, f.DhSig) is { } p:
                lock (_online) _online[id] = p;
                FriendOnline?.Invoke(id, true);
                break;
            case "off" when f.Id is { } id:
                bool had;
                lock (_online) had = _online.Remove(id);
                if (had) FriendOnline?.Invoke(id, false);
                break;
            case "req" when f.From is { } from && PartyIdentity.ParseCode(from) == from && from != me.Id: Requested?.Invoke(from); break;
            case "msg" when f.From is { } from:
                PartyPeer? peer;
                lock (_online) _online.TryGetValue(from, out peer);
                if (peer is null || me.Open(peer, f.Data) is not { } plain) break;
                PartyMessage? m;
                try { m = JsonSerializer.Deserialize<PartyMessage>(plain); } catch (JsonException) { break; }
                if (m is not null && Fresh(m)) Received?.Invoke(from, m with { Name = Clean(m.Name, 24), Game = Clean(m.Game, 60) });
                break;
        }
    }

    /// <summary>Recent, and not one that's already come (the server could send a message again).</summary>
    private bool Fresh(PartyMessage m)
    {
        var now = DateTimeOffset.UtcNow;
        if (m.MessageId.Length is 0 or > 64 || m.SentAt < now.Add(-MaxAge).ToUnixTimeSeconds() || m.SentAt > now.Add(MaxAge).ToUnixTimeSeconds()) return false;
        foreach (var old in _seen.Where(s => now - s.Value > MaxAge * 3).Select(s => s.Key).ToList()) _seen.Remove(old);
        return _seen.TryAdd(m.MessageId, now);
    }

    /// <summary>A name as it's shown: one line, no control characters, not too long.</summary>
    public static string Clean(string? s, int max)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
        return t.Length > max ? t[..max].TrimEnd() : t;
    }

    /// <summary>The friend list changed: tell the server who may see you.</summary>
    public Task FriendsChangedAsync() => _ws is { } ws && Connected ? TryWrite(ws, Allow()) : Task.CompletedTask;

    /// <summary>Asks someone to be friends (they hear it if they're online now; nobody's told which).</summary>
    public Task RequestAsync(string id) => _ws is { } ws && Connected ? TryWrite(ws, new Frame("req", To: id)) : Task.CompletedTask;

    /// <summary>Sends to a friend who's online. False if they aren't.</summary>
    public async Task<bool> SendAsync(string id, PartyMessage m)
    {
        PartyPeer? p;
        lock (_online) _online.TryGetValue(id, out p);
        if (p is null || _ws is not { } ws || !Connected) return false;
        var plain = JsonSerializer.SerializeToUtf8Bytes(m with { MessageId = Guid.NewGuid().ToString("N"), SentAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        return await TryWrite(ws, new Frame("msg", To: id, Data: me.Seal(p, plain)));
    }

    private async Task<bool> TryWrite(ClientWebSocket ws, Frame f)
    {
        try { await WriteAsync(ws, f, _stop.Token); return true; }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { return false; }
    }

    private async Task WriteAsync(ClientWebSocket ws, Frame f, CancellationToken ct)
    {
        await _sending.WaitAsync(ct);
        try { await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(f, Json), WebSocketMessageType.Text, true, ct); }
        finally { _sending.Release(); }
    }

    private static async Task<Frame?> ReadAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[32 << 10];
        int n = 0;
        while (true)
        {
            var r = await ws.ReceiveAsync(buf.AsMemory(n), ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            n += r.Count;
            if (r.EndOfMessage) return JsonSerializer.Deserialize<Frame>(buf.AsSpan(0, n));
            if (n == buf.Length) throw new IOException("message too long");
        }
    }

    private void Gone()
    {
        _ws = null;
        List<string> were;
        lock (_online) { were = [.. _online.Keys]; _online.Clear(); }
        foreach (var id in were) FriendOnline?.Invoke(id, false);
        if (!Connected) return;
        Connected = false;
        ConnectedChanged?.Invoke(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_run is not null) try { await _run; } catch (OperationCanceledException) { }
    }
}
