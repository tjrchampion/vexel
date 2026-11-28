namespace XStream.Core.Live;

/// <summary>Where "Go live" sends the stream.</summary>
public enum LiveService { Twitch, YouTube, Custom }

/// <summary>
/// The streaming sites' ingest addresses and how much bitrate each takes. Vexel passes the console's own H.264
/// through untouched (no re-encoding, so no extra lag or CPU), which means the only way to fit a site's limit is to
/// ask the console for less: the session caps its bitrate while live (the same mechanism Play together uses).
/// </summary>
public static class LiveServices
{
    public static string Name(LiveService s) => s switch { LiveService.Twitch => "Twitch", LiveService.YouTube => "YouTube", _ => "your server" };

    /// <summary>Secure ingest (RTMPS): Twitch's global auto-routing address, YouTube's primary one.</summary>
    public static string DefaultUrl(LiveService s) => s switch
    {
        LiveService.Twitch => "rtmps://ingest.global-contribute.live-video.net/app",
        LiveService.YouTube => "rtmps://a.rtmps.youtube.com:443/live2",
        _ => "",
    };

    /// <summary>
    /// The site's video limit in Mbps (0: none known). Twitch recommends at most 6 Mbps (more risks being cut off and
    /// loses viewers the quality options); YouTube takes up to 51 Mbps.
    /// </summary>
    public static double LimitMbps(LiveService s) => s switch { LiveService.Twitch => 6, LiveService.YouTube => 51, _ => 0 };

    /// <summary>The address to publish to, or null with a plain reason.</summary>
    public static (RtmpUrl? Url, string Problem) Resolve(LiveService s, string? customUrl)
    {
        string url = s == LiveService.Custom ? customUrl?.Trim() ?? "" : DefaultUrl(s);
        if (url.Length == 0) return (null, "Add your server's RTMP address in Settings");
        return RtmpUrl.Parse(url) is { } u ? (u, "") : (null, "The server address should start with rtmp:// or rtmps://");
    }

    /// <summary>
    /// The console's bitrate cap while live, in Mbps: the chosen cap, else the site's limit; null for no cap.
    /// </summary>
    public static double? CapMbps(LiveService s, bool cap, double chosenMbps)
    {
        if (!cap) return null;
        double mbps = chosenMbps > 0 ? chosenMbps : LimitMbps(s);
        return mbps > 0 ? Math.Clamp(mbps, 2, 100) : null;
    }
}
