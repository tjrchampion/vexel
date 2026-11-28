using System.Globalization;
using System.Xml.Linq;

namespace XStream.Core.Pc;

/// <summary>What a gaming PC says about itself (GET /serverinfo).</summary>
public sealed record PcServerInfo
{
    public string HostName { get; init; } = "";
    /// <summary>The host's own id (a GUID): how a PC is recognised when its address changes.</summary>
    public string UniqueId { get; init; } = "";
    /// <summary>GameStream protocol version, e.g. "7.1.431.-1". The major number picks the pairing hash (7+: SHA-256).</summary>
    public string AppVersion { get; init; } = "";
    public string GfeVersion { get; init; } = "";
    public int HttpsPort { get; init; } = GameStreamPorts.Https;
    public int ExternalPort { get; init; } = GameStreamPorts.Http;
    public string Mac { get; init; } = "";
    public string LocalIp { get; init; } = "";
    /// <summary>True when this client's certificate is paired (only meaningful over HTTPS; HTTP always says 0 on Sunshine).</summary>
    public bool Paired { get; init; }
    /// <summary>The app running now (0: none).</summary>
    public int CurrentGame { get; init; }
    /// <summary>e.g. SUNSHINE_SERVER_FREE / SUNSHINE_SERVER_BUSY (GFE: MJOLNIR_STATE_SERVER_AVAILABLE...).</summary>
    public string State { get; init; } = "";
    /// <summary>Bit flags of codecs the host can send (0x01 H.264, 0x100 HEVC, ...); 0 when not reported.</summary>
    public int CodecModeSupport { get; init; }
    public bool Busy => State.EndsWith("_SERVER_BUSY", StringComparison.OrdinalIgnoreCase);
    /// <summary>Sunshine reports itself in the GFE version (or not at all); kept for the log.</summary>
    public int MajorVersion => int.TryParse(AppVersion.Split('.')[0], out var v) ? v : 0;
}

/// <summary>One app the host offers (Desktop, Steam Big Picture, a game added in Sunshine).</summary>
public sealed record PcApp(int Id, string Title, bool HdrSupported = false);

/// <summary>Where the stream lives after /launch or /resume.</summary>
public sealed record PcSessionUrl(string Url)
{
    /// <summary>The RTSP host and port (rtsp://host:port). Encrypted RTSP (rtspenc://) isn't supported.</summary>
    public bool Encrypted => Url.StartsWith("rtspenc://", StringComparison.OrdinalIgnoreCase);
}

public static class GameStreamPorts
{
    public const int Http = 47989, Https = 47984, Rtsp = 48010, Video = 47998, Control = 47999, Audio = 48000;
}

/// <summary>The host answered but refused (status_code other than 200), e.g. 401 when not paired.</summary>
public sealed class GameStreamException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// The XML the GameStream HTTP API answers with: always a &lt;root status_code="200"&gt; element with simple child
/// elements. Unknown elements are ignored; a non-200 status (or a missing root) throws <see cref="GameStreamException"/>.
/// </summary>
public static class GameStreamXml
{
    public static XElement Root(string xml)
    {
        XElement root;
        try { root = XDocument.Parse(xml.Trim()).Root ?? throw new FormatException(); }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
        { throw new GameStreamException(0, "The PC sent an answer Vexel doesn't understand"); }
        int status = int.TryParse((string?)root.Attribute("status_code"), out var s) ? s : 200;
        if (status != 200)
            throw new GameStreamException(status, (string?)root.Attribute("status_message") is { Length: > 0 } m ? m : $"The PC refused (status {status})");
        return root;
    }

    public static string? Value(XElement root, string name) =>
        root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim();

    private static int Int(XElement root, string name, int fallback = 0) =>
        int.TryParse(Value(root, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public static PcServerInfo ParseServerInfo(string xml)
    {
        var r = Root(xml);
        return new PcServerInfo
        {
            HostName = Value(r, "hostname") ?? "",
            UniqueId = Value(r, "uniqueid") ?? "",
            AppVersion = Value(r, "appversion") ?? "",
            GfeVersion = Value(r, "GfeVersion") ?? "",
            HttpsPort = Int(r, "HttpsPort", GameStreamPorts.Https),
            ExternalPort = Int(r, "ExternalPort", GameStreamPorts.Http),
            Mac = Value(r, "mac") ?? "",
            LocalIp = Value(r, "LocalIP") ?? "",
            Paired = Int(r, "PairStatus") == 1,
            CurrentGame = Int(r, "currentgame"),
            State = Value(r, "state") ?? "",
            CodecModeSupport = Int(r, "ServerCodecModeSupport"),
        };
    }

    public static List<PcApp> ParseAppList(string xml)
    {
        var r = Root(xml);
        var apps = new List<PcApp>();
        foreach (var a in r.Elements().Where(e => e.Name.LocalName == "App"))
        {
            if (!int.TryParse(Value(a, "ID"), out var id)) continue;
            apps.Add(new PcApp(id, Value(a, "AppTitle") ?? $"App {id}", Value(a, "IsHdrSupported") == "1"));
        }
        return apps;
    }

    /// <summary>/launch and /resume: the RTSP address (sessionUrl0; older hosts: none, so rtsp://host:48010).</summary>
    public static PcSessionUrl ParseLaunch(string xml, string host)
    {
        var r = Root(xml);
        // gamesession / resume is 0 when the host couldn't start the app.
        var ok = Value(r, "gamesession") ?? Value(r, "resume");
        if (ok == "0") throw new GameStreamException(0, "The PC couldn't start the app");
        var url = Value(r, "sessionUrl0");
        return new PcSessionUrl(string.IsNullOrEmpty(url) ? $"rtsp://{host}:{GameStreamPorts.Rtsp}" : url);
    }

    /// <summary>A pairing step's answer: &lt;paired&gt;1&lt;/paired&gt; plus that step's field.</summary>
    public static (bool Paired, string? Field) ParsePair(string xml, string? field)
    {
        var r = Root(xml);
        return (Value(r, "paired") == "1", field is null ? null : Value(r, field));
    }

    // ---- Answers, for the fake host (tests and `xstream pc fake-host`) ------------------------------------

    public static string Answer(params (string Name, object Value)[] fields)
    {
        var root = new XElement("root", new XAttribute("status_code", 200));
        foreach (var (n, v) in fields) root.Add(new XElement(n, Convert.ToString(v, CultureInfo.InvariantCulture)));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + root.ToString(SaveOptions.DisableFormatting);
    }

    public static string Error(int status, string message) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        new XElement("root", new XAttribute("status_code", status), new XAttribute("status_message", message)).ToString(SaveOptions.DisableFormatting);

    public static string AppList(IEnumerable<PcApp> apps)
    {
        var root = new XElement("root", new XAttribute("status_code", 200));
        foreach (var a in apps)
            root.Add(new XElement("App", new XElement("IsHdrSupported", a.HdrSupported ? 1 : 0), new XElement("AppTitle", a.Title), new XElement("ID", a.Id)));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + root.ToString(SaveOptions.DisableFormatting);
    }
}
