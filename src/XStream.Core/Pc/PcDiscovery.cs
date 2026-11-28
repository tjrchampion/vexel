using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace XStream.Core.Pc;

/// <summary>A gaming PC that answered on the local network.</summary>
public sealed record DiscoveredPc(string Name, string Address, int Port);

/// <summary>
/// Finds GameStream hosts on the local network with multicast DNS: one PTR question for "_nvstream._tcp.local" to
/// 224.0.0.251:5353 from an ordinary port (a "legacy unicast" query, RFC 6762 §6.7, so answers come straight back to
/// us and nothing needs port 5353), repeated a few times. Hosts answer with PTR (instance), SRV (target and port) and
/// A records.
/// </summary>
public static class PcDiscovery
{
    public const string Service = "_nvstream._tcp.local";
    private const ushort TypeA = 1, TypePtr = 12, TypeSrv = 33, TypeAaaa = 28;

    public static byte[] Query(ushort id = 0)
    {
        var q = new List<byte>();
        void U16(int v) { q.Add((byte)(v >> 8)); q.Add((byte)v); }
        U16(id); U16(0); U16(1); U16(0); U16(0); U16(0);
        foreach (var label in Service.Split('.')) { q.Add((byte)label.Length); q.AddRange(Encoding.ASCII.GetBytes(label)); }
        q.Add(0);
        U16(TypePtr);
        U16(0x8001); // IN, unicast response wanted
        return q.ToArray();
    }

    private static string ReadName(ReadOnlySpan<byte> m, ref int o)
    {
        var labels = new List<string>();
        int pos = o, jumps = 0;
        bool jumped = false;
        while (pos < m.Length)
        {
            byte len = m[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= m.Length || ++jumps > 32) throw new FormatException("bad name pointer");
                int target = ((len & 0x3F) << 8) | m[pos + 1];
                if (!jumped) o = pos + 2;
                jumped = true;
                pos = target;
                continue;
            }
            if (pos + 1 + len > m.Length) throw new FormatException("bad label");
            labels.Add(Encoding.UTF8.GetString(m.Slice(pos + 1, len)));
            pos += 1 + len;
        }
        if (!jumped) o = pos;
        return string.Join('.', labels);
    }

    /// <summary>The hosts in one mDNS answer (PTR → SRV → A, all in the same message, as responders send them).</summary>
    public static List<DiscoveredPc> Parse(ReadOnlySpan<byte> m, IPAddress? from = null)
    {
        var found = new List<DiscoveredPc>();
        if (m.Length < 12) return found;
        int qd = BinaryPrimitives.ReadUInt16BigEndian(m[4..]);
        int records = BinaryPrimitives.ReadUInt16BigEndian(m[6..]) + BinaryPrimitives.ReadUInt16BigEndian(m[8..]) + BinaryPrimitives.ReadUInt16BigEndian(m[10..]);
        int o = 12;
        var instances = new List<string>();
        var srv = new Dictionary<string, (string Target, int Port)>(StringComparer.OrdinalIgnoreCase);
        var addrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < qd; i++) { ReadName(m, ref o); o += 4; }
            for (int i = 0; i < records && o < m.Length; i++)
            {
                string name = ReadName(m, ref o);
                if (o + 10 > m.Length) break;
                ushort type = BinaryPrimitives.ReadUInt16BigEndian(m[o..]);
                int len = BinaryPrimitives.ReadUInt16BigEndian(m[(o + 8)..]);
                int data = o + 10;
                if (data + len > m.Length) break;
                switch (type)
                {
                    case TypePtr when name.Equals(Service, StringComparison.OrdinalIgnoreCase):
                    {
                        int p = data;
                        instances.Add(ReadName(m, ref p));
                        break;
                    }
                    case TypeSrv when len >= 7:
                    {
                        int port = BinaryPrimitives.ReadUInt16BigEndian(m[(data + 4)..]);
                        int p = data + 6;
                        srv[name] = (ReadName(m, ref p), port);
                        break;
                    }
                    case TypeA when len == 4:
                        addrs.TryAdd(name, new IPAddress(m.Slice(data, 4)).ToString());
                        break;
                    case TypeAaaa when len == 16:
                        addrs.TryAdd(name, new IPAddress(m.Slice(data, 16)).ToString());
                        break;
                }
                o = data + len;
            }
        }
        catch (FormatException) { /* use what was read */ }
        foreach (var inst in instances.Distinct())
        {
            string label = inst.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase) ? inst[..^(Service.Length + 1)] : inst;
            int port = GameStreamPorts.Http;
            string? addr = null;
            if (srv.TryGetValue(inst, out var s)) { port = s.Port; addrs.TryGetValue(s.Target, out addr); }
            addr ??= from?.ToString();
            if (addr is not null) found.Add(new DiscoveredPc(label, addr, port));
        }
        return found;
    }

    /// <summary>Ask the network for a moment and collect who answers (each PC once).</summary>
    public static async Task<List<DiscoveredPc>> BrowseAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var found = new Dictionary<string, DiscoveredPc>();
        var sockets = new List<UdpClient>();
        // One socket per IPv4 interface address, so the question goes out on every network (Wi-Fi and Ethernet).
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || !ni.SupportsMulticast || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    try { sockets.Add(new UdpClient(new IPEndPoint(ua.Address, 0))); } catch (SocketException) { }
        }
        if (sockets.Count == 0) sockets.Add(new UdpClient(0));
        var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
        var q = Query();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(duration);
        var listeners = sockets.Select(async s =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var r = await s.ReceiveAsync(cts.Token);
                    foreach (var pc in Parse(r.Buffer, r.RemoteEndPoint.Address)) lock (found) found[pc.Address] = pc;
                }
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }
        }).ToList();
        try
        {
            for (int i = 0; i < 3 && !cts.IsCancellationRequested; i++)
            {
                foreach (var s in sockets) try { await s.SendAsync(q, group, cts.Token); } catch (SocketException) { }
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(800, duration.TotalMilliseconds / 3)), cts.Token);
            }
            await Task.WhenAll(listeners);
        }
        catch (OperationCanceledException) { }
        foreach (var s in sockets) s.Dispose();
        lock (found) return found.Values.ToList();
    }

    /// <summary>An answer like a host sends (tests).</summary>
    public static byte[] Answer(string instance, string target, IPAddress address, int port)
    {
        var m = new List<byte>();
        void U16(int v) { m.Add((byte)(v >> 8)); m.Add((byte)v); }
        void U32(uint v) { U16((int)(v >> 16)); U16((int)(v & 0xFFFF)); }
        byte[] Name(string n) { var b = new List<byte>(); foreach (var l in n.Split('.')) { b.Add((byte)l.Length); b.AddRange(Encoding.UTF8.GetBytes(l)); } b.Add(0); return b.ToArray(); }
        U16(0); U16(0x8400); U16(0); U16(1); U16(0); U16(2);
        string full = instance + "." + Service;
        // PTR
        m.AddRange(Name(Service)); U16(TypePtr); U16(1); U32(120);
        var ptr = Name(full); U16(ptr.Length); m.AddRange(ptr);
        // SRV
        m.AddRange(Name(full)); U16(TypeSrv); U16(0x8001); U32(120);
        var t = Name(target); U16(6 + t.Length); U16(0); U16(0); U16(port); m.AddRange(t);
        // A
        m.AddRange(Name(target)); U16(TypeA); U16(0x8001); U32(120); U16(4); m.AddRange(address.GetAddressBytes());
        return m.ToArray();
    }
}
