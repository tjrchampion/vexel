using System.Net;
using System.Net.Sockets;
using System.Text;

namespace XStream.Core.PlayStation;

/// <summary>
/// Finding consoles on the local network. A console answers a small HTTP-like UDP datagram ("SRCH") on its
/// discovery port (PS4 987, PS5 9302) with its name, id, model and whether it's on or in rest mode, the same
/// whether it's on or asleep. Waking one from rest mode needs its pairing, so the helper does that
/// (<see cref="PsRemote.WakeAsync"/>).
///
/// Message shapes: the PS4 second-screen discovery protocol as described by ps4-waker (MIT); the PS5 uses the same
/// shape on its own port with a newer protocol version.
/// </summary>
public static class PsDiscovery
{
    public const string VersionPs4 = "00020020", VersionPs5 = "00030010";

    public static string Version(PsConsoleKind kind) => kind == PsConsoleKind.PS5 ? VersionPs5 : VersionPs4;

    public static byte[] Search(PsConsoleKind kind) =>
        Encoding.ASCII.GetBytes($"SRCH * HTTP/1.1\ndevice-discovery-protocol-version:{Version(kind)}\n");

    /// <summary>Headers of a datagram ("key:value" lines after the first), keys in lower case.</summary>
    public static (string status, Dictionary<string, string> headers) ParseMessage(ReadOnlySpan<byte> data)
    {
        var text = Encoding.UTF8.GetString(data);
        var lines = text.Replace("\r", "").Split('\n');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int c = line.IndexOf(':');
            if (c > 0) headers[line[..c].Trim()] = line[(c + 1)..].Trim();
        }
        return (lines[0].Trim(), headers);
    }

    /// <summary>A console's answer to a search, or null if this isn't one.</summary>
    public static PsFoundConsole? ParseReply(ReadOnlySpan<byte> data, IPAddress from)
    {
        var (status, h) = ParseMessage(data);
        if (!status.StartsWith("HTTP/1.1 ", StringComparison.Ordinal)) return null;
        var parts = status.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], out int code)) return null;
        var power = code switch { 200 => PsPower.On, 620 => PsPower.Standby, _ => PsPower.Unknown };
        if (!h.TryGetValue("host-id", out var id) || id.Length == 0) return null;
        var kind = h.GetValueOrDefault("host-type", "").Equals("PS5", StringComparison.OrdinalIgnoreCase) ? PsConsoleKind.PS5 : PsConsoleKind.PS4;
        return new PsFoundConsole(from, kind, power, id, h.GetValueOrDefault("host-name", kind.ToString()),
            int.TryParse(h.GetValueOrDefault("host-request-port"), out int port) ? port : 0,
            h.GetValueOrDefault("system-version", ""), h.GetValueOrDefault("device-discovery-protocol-version", ""),
            h.GetValueOrDefault("running-app-titleid") is { Length: > 0 } t ? t : null,
            h.GetValueOrDefault("running-app-name") is { Length: > 0 } n ? n : null);
    }

    /// <summary>A console's answer (the fake console and tests build these).</summary>
    public static byte[] Reply(PsConsoleKind kind, PsPower power, string hostId, string name, int requestPort = 997,
        string systemVersion = "", string? titleId = null, string? title = null)
    {
        var sb = new StringBuilder(power == PsPower.Standby ? "HTTP/1.1 620 Server Standby\n" : "HTTP/1.1 200 Ok\n");
        sb.Append($"host-id:{hostId}\nhost-type:{(kind == PsConsoleKind.PS5 ? "PS5" : "PS4")}\nhost-name:{name}\n");
        sb.Append($"host-request-port:{requestPort}\n");
        if (systemVersion.Length > 0) sb.Append($"system-version:{systemVersion}\n");
        sb.Append($"device-discovery-protocol-version:{Version(kind)}\n");
        if (power == PsPower.On && titleId is not null) sb.Append($"running-app-titleid:{titleId}\nrunning-app-name:{title}\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>
    /// Ask for consoles and gather the answers for <paramref name="wait"/>. With no <paramref name="target"/> the
    /// question is broadcast on the local network; with one, only that address is asked.
    /// </summary>
    public static async Task<IReadOnlyList<PsFoundConsole>> DiscoverAsync(TimeSpan wait, IPAddress? target = null,
        PsEndpoints? ports = null, CancellationToken ct = default)
    {
        ports ??= PsEndpoints.Override;
        using var udp = new UdpClient(new IPEndPoint(target is { AddressFamily: AddressFamily.InterNetworkV6 } ? IPAddress.IPv6Any : IPAddress.Any, 0));
        udp.EnableBroadcast = target is null;
        var to = target ?? IPAddress.Broadcast;
        var found = new Dictionary<string, PsFoundConsole>();
        // Both kinds at once (a home may have a PS4 and a PS5); with the ports moved (testing) once is enough.
        (int port, PsConsoleKind kind)[] asks = ports is not null
            ? [(ports.Discovery, PsConsoleKind.PS5)]
            : [(PsEndpoints.DiscoveryPs4, PsConsoleKind.PS4), (PsEndpoints.DiscoveryPs5, PsConsoleKind.PS5)];
        async Task Ask()
        {
            foreach (var (port, kind) in asks)
                try { await udp.SendAsync(Search(kind), new IPEndPoint(to, port), ct); }
                catch (SocketException) { /* no route for one of them: the other may still answer */ }
        }
        await Ask();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        // Datagrams get lost: ask again part way through.
        _ = Task.Delay(wait / 3, timeout.Token).ContinueWith(_ => Ask(), TaskContinuationOptions.OnlyOnRanToCompletion);
        try
        {
            while (true)
            {
                var r = await udp.ReceiveAsync(timeout.Token);
                if (ParseReply(r.Buffer, r.RemoteEndPoint.Address) is { } c) found[c.HostId] = c;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return found.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Ask one console again and again until it says it's on (after a wake), or give up.</summary>
    public static async Task<PsFoundConsole?> WaitUntilOnAsync(IPAddress address, TimeSpan limit, PsEndpoints? ports = null, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            var r = await DiscoverAsync(TimeSpan.FromSeconds(1), address, ports, ct);
            if (r.FirstOrDefault(c => c.Power == PsPower.On) is { } on) return on;
        }
        return null;
    }
}
