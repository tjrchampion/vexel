using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace XStream.Core.Pc;

/// <summary>An RTSP request or response: start line, headers (case-insensitive), body.</summary>
public sealed class RtspMessage
{
    public string StartLine { get; init; } = "";
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string Body { get; init; } = "";

    public string? this[string name] => Headers.TryGetValue(name, out var v) ? v : null;
    /// <summary>Responses: the status code (0 for requests).</summary>
    public int Status => StartLine.StartsWith("RTSP/", StringComparison.Ordinal) && StartLine.Split(' ') is { Length: >= 2 } p && int.TryParse(p[1], out var s) ? s : 0;
    public string Method => StartLine.Split(' ')[0];
    public string Target => StartLine.Split(' ') is { Length: >= 2 } p ? p[1] : "";

    public string ToText()
    {
        var sb = new StringBuilder(StartLine).Append("\r\n");
        foreach (var (k, v) in Headers) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        if (Body.Length > 0 && !Headers.ContainsKey("Content-Length")) sb.Append("Content-Length: ").Append(Encoding.UTF8.GetByteCount(Body)).Append("\r\n");
        return sb.Append("\r\n").Append(Body).ToString();
    }

    /// <summary>Read one message from a stream: headers to the blank line, then Content-Length bytes (or to the end).</summary>
    public static async Task<RtspMessage?> ReadAsync(Stream s, CancellationToken ct)
    {
        var head = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one, ct);
            if (n == 0) { if (head.Length == 0) return null; break; }
            head.WriteByte(one[0]);
            var h = head.GetBuffer();
            long l = head.Length;
            if (l >= 4 && h[l - 4] == '\r' && h[l - 3] == '\n' && h[l - 2] == '\r' && h[l - 1] == '\n') break;
            if (l > 64 * 1024) throw new IOException("RTSP header too long");
        }
        var lines = Encoding.UTF8.GetString(head.ToArray()).Split("\r\n");
        var m = new RtspMessage { StartLine = lines[0].Trim() };
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) m.Headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        byte[] body;
        if (int.TryParse(m["Content-Length"], out var len) && len > 0)
        {
            body = new byte[len];
            int got = 0;
            while (got < len)
            {
                int n = await s.ReadAsync(body.AsMemory(got), ct);
                if (n == 0) break;
                got += n;
            }
            body = body[..got];
        }
        else if (m.Status != 0 && m["Content-Length"] is null)
        {
            // Some hosts close the connection instead of saying how long the body is.
            // Read to the close, or until nothing more comes for half a second (a host that keeps the connection open).
            var rest = new MemoryStream();
            var buf = new byte[4096];
            try
            {
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(500);
                    int n = await s.ReadAsync(buf, idle.Token);
                    if (n == 0) break;
                    rest.Write(buf, 0, n);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (IOException) { }
            body = rest.ToArray();
        }
        else body = [];
        return new RtspMessage { StartLine = m.StartLine, Body = Encoding.UTF8.GetString(body) }.With(m.Headers);
    }

    private RtspMessage With(Dictionary<string, string> h) { foreach (var (k, v) in h) Headers[k] = v; return this; }
}

/// <summary>What the PC said in DESCRIBE (its SDP), the parts that matter to the client.</summary>
public sealed record PcDescribe(string Sdp)
{
    private string? Attr(string name)
    {
        foreach (var line in Sdp.Split('\n'))
        {
            var l = line.Trim();
            if (l.StartsWith("a=" + name + ":", StringComparison.OrdinalIgnoreCase)) return l[(name.Length + 3)..].Trim();
        }
        return null;
    }
    private uint Flags(string name) =>
        Attr(name) is { } v && uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var f) ? f : 0;

    /// <summary>Sunshine: encryption the host can do / wants (bits: 0x01 control stream, 0x02 video, 0x04 audio).</summary>
    public uint EncryptionSupported => Flags("x-ss-general.encryptionSupported");
    public uint EncryptionRequested => Flags("x-ss-general.encryptionRequested");
    public uint FeatureFlags => Flags("x-ss-general.featureFlags");
    /// <summary>HEVC on offer (the host lists an HEVC parameter set).</summary>
    public bool Hevc => Sdp.Contains("sprop-parameter-sets=AAAAAU", StringComparison.Ordinal);
    public bool IsSunshine => Attr("x-ss-general.featureFlags") is not null || Attr("x-ss-general.encryptionSupported") is not null;
}

public static class PcEncryption
{
    public const uint Control = 0x01, Video = 0x02, Audio = 0x04;
}

/// <summary>Where the PC's streams are, from SETUP.</summary>
public sealed record PcStreamPorts(int Audio, int Video, int Control, string? AudioPing, string? VideoPing, uint ConnectData);

/// <summary>
/// The RTSP conversation that sets a stream up (TCP, port 48010): OPTIONS, DESCRIBE, SETUP for audio, video and
/// control (each answer gives that stream's port, the session id, and on Sunshine a ping payload or connect data),
/// ANNOUNCE with the client's stream settings as SDP attributes, then PLAY. Each request goes on a fresh TCP
/// connection (GameStream hosts handle one request per connection).
/// </summary>
public sealed class PcRtspClient(string host, int port)
{
    private int _cseq;
    private string? _session;
    public string? Session => _session;
    /// <summary>Every exchange, for the session log.</summary>
    public Action<string>? Log { get; set; }
    private string Base => $"rtsp://{(host.Contains(':') ? "[" + host + "]" : host)}:{port}";

    public async Task<RtspMessage> RequestAsync(string method, string target, string body = "", Dictionary<string, string>? extra = null, CancellationToken ct = default)
    {
        var req = new RtspMessage { StartLine = $"{method} {target} RTSP/1.0", Body = body };
        req.Headers["CSeq"] = (++_cseq).ToString(CultureInfo.InvariantCulture);
        req.Headers["X-GS-ClientVersion"] = "14";
        req.Headers["Host"] = host;
        if (_session is not null) req.Headers["Session"] = _session;
        if (extra is not null) foreach (var (k, v) in extra) req.Headers[k] = v;
        using var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token);
            var s = tcp.GetStream();
            var bytes = Encoding.UTF8.GetBytes(req.ToText());
            await s.WriteAsync(bytes, cts.Token);
            var resp = await RtspMessage.ReadAsync(s, cts.Token) ?? throw new IOException("The PC closed the RTSP connection");
            Log?.Invoke($"RTSP {method} {target}: {resp.StartLine}");
            if (resp.Status != 200) throw new GameStreamException(resp.Status, $"The PC refused to set up the stream ({method}: {resp.StartLine})");
            return resp;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException($"The PC didn't answer RTSP {method}"); }
    }

    private static int Port(RtspMessage r, int fallback)
    {
        // Transport: server_port=48000  (sometimes with more ;-separated parts)
        foreach (var part in (r["Transport"] ?? "").Split(';'))
            if (part.Trim().StartsWith("server_port=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(part.Trim()[12..].Split('-')[0], out var p)) return p;
        return fallback;
    }

    public async Task<(PcDescribe Describe, PcStreamPorts Ports)> SetUpAsync(Func<PcDescribe, string> announce, CancellationToken ct)
    {
        await RequestAsync("OPTIONS", Base, ct: ct);
        var d = await RequestAsync("DESCRIBE", Base, extra: new() { ["Accept"] = "application/sdp", ["If-Modified-Since"] = "Thu, 01 Jan 1970 00:00:00 GMT" }, ct: ct);
        var describe = new PcDescribe(d.Body);
        var setupHeaders = new Dictionary<string, string> { ["Transport"] = "unicast;X-GS-ClientPort=50000-50001", ["If-Modified-Since"] = "Thu, 01 Jan 1970 00:00:00 GMT" };
        var a = await RequestAsync("SETUP", "streamid=audio/0/0", extra: setupHeaders, ct: ct);
        _session = a["Session"]?.Split(';')[0].Trim();
        var v = await RequestAsync("SETUP", "streamid=video/0/0", extra: setupHeaders, ct: ct);
        var c = await RequestAsync("SETUP", "streamid=control/13/0", extra: setupHeaders, ct: ct);
        uint connect = uint.TryParse(c["X-SS-Connect-Data"], out var cd) ? cd : 0;
        var ports = new PcStreamPorts(Port(a, GameStreamPorts.Audio), Port(v, GameStreamPorts.Video), Port(c, GameStreamPorts.Control),
            a["X-SS-Ping-Payload"], v["X-SS-Ping-Payload"], connect);
        var body = announce(describe);
        await RequestAsync("ANNOUNCE", "streamid=control/13/0", body, new() { ["Content-type"] = "application/sdp" }, ct);
        await RequestAsync("PLAY", "/", ct: ct);
        return (describe, ports);
    }

    /// <summary>The client's stream settings as ANNOUNCE's SDP.</summary>
    public static string Announce(string localIp, PcLaunchOptions o, int packetSize, uint encryption, int fecPercent = 20)
    {
        var a = new List<(string, object)>
        {
            ("x-nv-video[0].clientViewportWd", o.Width), ("x-nv-video[0].clientViewportHt", o.Height),
            ("x-nv-video[0].maxFPS", o.Fps), ("x-nv-video[0].packetSize", packetSize),
            ("x-nv-video[0].rateControlMode", 4), ("x-nv-video[0].timeoutLengthMs", 7000),
            ("x-nv-video[0].framesWithInvalidRefThreshold", 0),
            ("x-nv-video[0].initialBitrateKbps", o.BitrateKbps), ("x-nv-video[0].initialPeakBitrateKbps", o.BitrateKbps),
            ("x-nv-vqos[0].bw.minimumBitrateKbps", o.BitrateKbps), ("x-nv-vqos[0].bw.maximumBitrateKbps", o.BitrateKbps),
            ("x-ml-video.configuredBitrateKbps", o.BitrateKbps),
            ("x-nv-vqos[0].fec.enable", 1), ("x-nv-vqos[0].fec.repairPercent", fecPercent),
            ("x-nv-vqos[0].videoQualityScoreUpdateTime", 5000), ("x-nv-vqos[0].qosTrafficType", 5), ("x-nv-aqos.qosTrafficType", 4),
            ("x-nv-general.featureFlags", 167),
            ("x-nv-video[0].maxNumReferenceFrames", 1), // no reference picture invalidation: a loss means a new keyframe
            // H.264 (0), or for HDR: HEVC (1), HDR dynamic range, and BT.2020 colour (encoderCscMode: colour space << 1 |
            // full range; 2 = BT.2020, limited range).
            ("x-nv-clientSupportHevc", o.Hdr ? 1 : 0), ("x-nv-vqos[0].bitStreamFormat", o.Hdr ? 1 : 0),
            ("x-nv-video[0].dynamicRangeMode", o.Hdr ? 1 : 0), ("x-nv-video[0].encoderCscMode", o.Hdr ? 2 << 1 : 0),
            ("x-nv-audio.surround.numChannels", 2), ("x-nv-audio.surround.channelMask", 3), ("x-nv-audio.surround.enable", 0),
            ("x-nv-audio.surround.AudioQuality", 0), ("x-nv-aqos.packetDuration", 5),
            ("x-ss-general.encryptionEnabled", encryption),
            ("x-ss-video[0].chromaSamplingType", 0),
        };
        var sb = new StringBuilder();
        sb.Append("v=0\r\n");
        sb.Append($"o=android 0 14 IN {(localIp.Contains(':') ? "IPv6" : "IPv4")} {localIp}\r\n");
        sb.Append("s=NVIDIA Streaming Client\r\n");
        foreach (var (k, v) in a) sb.Append("a=").Append(k).Append(':').Append(Convert.ToString(v, CultureInfo.InvariantCulture)).Append(" \r\n");
        sb.Append("t=0 0\r\n");
        sb.Append("m=video ").Append(GameStreamPorts.Video).Append("  \r\n");
        return sb.ToString();
    }

    /// <summary>One attribute's value from an ANNOUNCE body (the fake host reads the client's settings back).</summary>
    public static string? AnnounceValue(string sdp, string name)
    {
        foreach (var line in sdp.Split('\n'))
        {
            var l = line.Trim();
            if (l.StartsWith("a=" + name + ":", StringComparison.Ordinal)) return l[(name.Length + 3)..].Trim();
        }
        return null;
    }
}
