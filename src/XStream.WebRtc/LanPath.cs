using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using XStream.Core.Xbox;

namespace XStream.WebRtc;

/// <summary>Reaching a console on the same network: the addresses worth trying, and what's in the way when none works.</summary>
public static class LanPath
{
    /// <summary>The port consoles stream from: live, every home connection came from it, whatever the console listed.</summary>
    public const int ConsolePort = 9002;

    private static IPAddress? Address(IceCandidate c) =>
        c.Candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 5 } p && IPAddress.TryParse(p[4], out var ip) ? ip : null;

    public static bool IsHome(IPAddress ip) => ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes() is var b
        && (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168));

    public static IReadOnlyList<IPAddress> ConsoleAddresses(IEnumerable<IceCandidate> remote) =>
        remote.Select(Address).Where(a => a is not null && IsHome(a)).Select(a => a!).Distinct().ToList();

    /// <summary>
    /// Adds the console's home address at its streaming port where it wasn't listed. Asking there first also opens a firewall
    /// that drops what it didn't ask for (Windows, on a Wi-Fi network it calls public): waiting for the console's question doesn't.
    /// </summary>
    public static IEnumerable<IceCandidate> Expand(IEnumerable<IceCandidate> remote)
    {
        var all = remote.ToList();
        foreach (var c in all) yield return c;
        var listed = all.Select(c => (Address(c), c.Candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(5))).ToHashSet();
        foreach (var ip in ConsoleAddresses(all))
            if (!listed.Contains((ip, ConsolePort.ToString())))
                yield return new IceCandidate($"candidate:20 1 UDP 1 {ip} {ConsolePort} typ host", "0", 0);
    }

    /// <summary>Why a console at these home addresses couldn't be reached, in plain words ("" when there's nothing to say).</summary>
    public static string Explain(IReadOnlyList<IPAddress> console)
    {
        if (console.Count == 0) return "";
        try
        {
            bool same = console.Any(OnOurNetwork), answers = console.Any(Answers);
            return Words(same, answers, VpnUp(), OperatingSystem.IsWindows());
        }
        catch { return ""; }
    }

    /// <summary>Public for tests.</summary>
    public static string Words(bool sameNetwork, bool answers, bool vpn, bool windows)
    {
        const string vpnHint = " A VPN is on here: turn it off, or let it reach your home network.";
        if (answers)
            return "The console is on this network, but the stream couldn't get through."
                + (vpn ? vpnHint : windows ? " Check Windows Security › Firewall: allow Vexel on both private and public networks (and any other security app), then try again."
                    : " Check that a firewall here isn't blocking Vexel, then try again.");
        if (sameNetwork)
            return "The console should be on this network, but it doesn't answer."
                + (vpn ? vpnHint : " Check it's on. If it is, the router may be keeping Wi-Fi devices apart: turn off guest network, 'AP isolation' or 'client isolation', or restart the router.");
        return vpn ? "The console couldn't be reached." + vpnHint
            : "The console is on another network from this device, and no way between them worked. Put both on the same Wi-Fi (not its guest network); away from home, turn on UPnP on the home router.";
    }

    private static bool OnOurNetwork(IPAddress ip)
    {
        uint Bits(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
        return NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and <= 32)
            .Any(u => (Bits(u.Address) ^ Bits(ip)) >> (32 - u.PrefixLength) == 0);
    }

    [DllImport("iphlpapi.dll")] private static extern int SendARP(uint dest, uint src, byte[] mac, ref uint len);

    /// <summary>Does anything answer there? Windows asks for its hardware address (a console needn't answer pings); elsewhere a ping.</summary>
    private static bool Answers(IPAddress ip)
    {
        if (OperatingSystem.IsWindows())
        {
            var mac = new byte[6];
            uint len = 6;
            if (SendARP(BitConverter.ToUInt32(ip.GetAddressBytes()), 0, mac, ref len) == 0 && len > 0) return true;
        }
        try { using var ping = new Ping(); return ping.Send(ip, 1000).Status == IPStatus.Success; }
        catch { return false; }
    }

    private static bool VpnUp() => NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up
        && (n.NetworkInterfaceType == NetworkInterfaceType.Ppp
            || new[] { "wireguard", "tailscale", "openvpn", "tap-windows", "nordlynx", "wintun", "proton", "mullvad", "zerotier", "cloudflare" }
                .Any(v => n.Description.Contains(v, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(v, StringComparison.OrdinalIgnoreCase))));
}
