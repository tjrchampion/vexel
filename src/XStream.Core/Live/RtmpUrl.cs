namespace XStream.Core.Live;

/// <summary>
/// A server address split the way RTMP needs it: rtmp(s)://host[:port]/app[/more]. The app (everything after the
/// host, e.g. "app" for Twitch, "live2" for YouTube) goes in "connect"; the stream key is published on it.
/// </summary>
public sealed record RtmpUrl(bool Secure, string Host, int Port, string App, string? Query = null)
{
    /// <summary>The tcUrl sent in "connect": the URL without the stream key.</summary>
    public string TcUrl => $"{(Secure ? "rtmps" : "rtmp")}://{Host}:{Port}/{App}{(Query is { Length: > 0 } q ? "?" + q : "")}";

    /// <summary>Parses rtmp:// and rtmps:// URLs (default ports 1935 and 443). Null if it isn't one.</summary>
    public static RtmpUrl? Parse(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        bool secure;
        if (url.StartsWith("rtmps://", StringComparison.OrdinalIgnoreCase)) secure = true;
        else if (url.StartsWith("rtmp://", StringComparison.OrdinalIgnoreCase)) secure = false;
        else return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Host.Length == 0) return null;
        string app = u.AbsolutePath.Trim('/');
        if (app.Length == 0) return null;
        int port = u.IsDefaultPort || u.Port <= 0 ? (secure ? 443 : 1935) : u.Port;
        return new RtmpUrl(secure, u.Host, port, Uri.UnescapeDataString(app), u.Query.TrimStart('?'));
    }
}
