using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using XStream.Core.Handheld;

namespace XStream.Core.Network;

/// <summary>A network in range (or saved, on a Mac). <see cref="Signal"/> is 0-100, -1 when the system doesn't say.</summary>
public sealed record WifiNetwork(string Name, int Signal, bool Secured, bool Saved, bool Connected, bool Joinable = true, string Auth = "");

/// <summary>How this device is connected now.</summary>
public sealed record WifiStatus(bool HasWifi, bool On, string? Name, int Signal, bool Wired)
{
    public static readonly WifiStatus None = new(false, false, null, -1, false);
    public bool Connected => Name is not null;
    /// <summary>0 (none) to 4, for the bars by the battery.</summary>
    public int Bars => !Connected ? 0 : Bars4(Signal);
    public static int Bars4(int signal) => signal < 0 ? 4 : signal >= 75 ? 4 : signal >= 50 ? 3 : signal >= 25 ? 2 : 1;
}

/// <summary>
/// Wi-Fi from inside Vexel: what's in range, joining, leaving, forgetting and the radio. Windows: the WLAN API. Linux and
/// the Deck: NetworkManager (nmcli). Mac: networksetup (saved networks; macOS keeps the list in range to itself). Every call
/// may take seconds: off the UI thread. Passwords go to the system and nowhere else.
/// </summary>
public static class Wifi
{
    public static WifiStatus Status()
    {
        try
        {
            if (Demo) return new(true, true, "Home 5G", 78, false);
            var s = OperatingSystem.IsWindows() ? WindowsWifi.Status() : OperatingSystem.IsLinux() ? LinuxWifi.Status() : OperatingSystem.IsMacOS() ? MacWifi.Status() : WifiStatus.None;
            return s with { Wired = Wired() };
        }
        catch { return WifiStatus.None; }
    }

    /// <summary>The networks (connected first, then the strongest), or why there's no list.</summary>
    public static (IReadOnlyList<WifiNetwork> Networks, string? Error) Scan()
    {
        try
        {
            if (Demo) return (Tidy([new("Home 5G", 78, true, true, true), new("Home", 64, true, true, false), new("Cafe Guest", 41, false, false, false), new("Neighbour", 22, true, false, false)]), null);
            var (list, error) = OperatingSystem.IsWindows() ? WindowsWifi.Scan() : OperatingSystem.IsLinux() ? LinuxWifi.Scan() : OperatingSystem.IsMacOS() ? MacWifi.Scan() : ([], "Not on this computer");
            return (Tidy(list), error);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return ([], "This computer has no Wi-Fi service"); }
        catch (Exception e) { return ([], e.Message); }
    }

    /// <summary>Joins a network. Null when connected, else why not.</summary>
    public static string? Join(WifiNetwork n, string? password)
    {
        try
        {
            if (Demo) return null;
            if (n.Secured && !n.Saved && Check(n, password) is { } no) return no;
            return OperatingSystem.IsWindows() ? WindowsWifi.Join(n, password) : OperatingSystem.IsLinux() ? LinuxWifi.Join(n, password) : MacWifi.Join(n, password);
        }
        catch (Exception e) { return e.Message; }
    }

    public static string? Leave() => Try(() => OperatingSystem.IsWindows() ? WindowsWifi.Leave() : OperatingSystem.IsLinux() ? LinuxWifi.Leave() : "Turn Wi-Fi off to leave the network on a Mac");
    public static string? Forget(WifiNetwork n) => Try(() => OperatingSystem.IsWindows() ? WindowsWifi.Forget(n.Name) : OperatingSystem.IsLinux() ? LinuxWifi.Forget(n.Name) : MacWifi.Forget(n.Name));
    public static string? TurnOn(bool on) => Try(() => OperatingSystem.IsWindows() ? WindowsWifi.TurnOn(on) : OperatingSystem.IsLinux() ? LinuxWifi.TurnOn(on) : MacWifi.TurnOn(on));
    public static bool CanLeave => !OperatingSystem.IsMacOS();

    private static bool Demo => Environment.GetEnvironmentVariable("XSTREAM_DEMO_WIFI") == "1";
    private static string? Try(Func<string?> f) { if (Demo) return null; try { return f(); } catch (Exception e) { return e.Message; } }

    /// <summary>A password no such network would take. Public for tests.</summary>
    public static string? Check(WifiNetwork n, string? password)
    {
        if (n.Auth == "enterprise") return $"{n.Name} signs in with an account: join it in the system's own settings";
        int len = Encoding.UTF8.GetByteCount(password ?? "");
        if (n.Auth == "wep") return len == 0 ? "Enter the password" : null;
        return len < 8 ? "A Wi-Fi password has at least 8 characters" : len > 64 ? "That's too long for a Wi-Fi password" : null;
    }

    /// <summary>One row for each name (its strongest), connected first. Public for tests.</summary>
    public static List<WifiNetwork> Tidy(IEnumerable<WifiNetwork> all) =>
        all.Where(n => n.Name.Length > 0).GroupBy(n => n.Name, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(n => n.Connected).ThenByDescending(n => n.Signal).First() with { Connected = g.Any(n => n.Connected), Saved = g.Any(n => n.Saved) })
            .OrderByDescending(n => n.Connected).ThenByDescending(n => n.Signal).ThenByDescending(n => n.Saved).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();

    private static bool Wired() => NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up
        && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
        && !n.Name.StartsWith("wl", StringComparison.Ordinal) && (!OperatingSystem.IsMacOS() || n.Name != MacWifi.Device())
        && n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)));

    /// <summary>The profile Windows keeps for a network with a password (or an open one). Public for tests.</summary>
    public static string WindowsProfile(string name, string auth, string? password)
    {
        static string X(string s) => SecurityElement.Escape(s) ?? "";
        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(name));
        string security = auth switch
        {
            "open" => "<authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption>",
            "owe" => "<authEncryption><authentication>OWE</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>",
            "wep" => "<authEncryption><authentication>open</authentication><encryption>WEP</encryption><useOneX>false</useOneX></authEncryption>" + Key("networkKey"),
            _ => $"<authEncryption><authentication>{(auth == "sae" ? "WPA3SAE" : auth == "wpa" ? "WPAPSK" : "WPA2PSK")}</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>" + Key(password?.Length == 64 ? "networkKey" : "passPhrase"),
        };
        string Key(string type) => $"<sharedKey><keyType>{type}</keyType><protected>false</protected><keyMaterial>{X(password ?? "")}</keyMaterial></sharedKey>";
        return "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">"
            + $"<name>{X(name)}</name><SSIDConfig><SSID><hex>{hex}</hex><name>{X(name)}</name></SSID></SSIDConfig>"
            + $"<connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security>{security}</security></MSM></WLANProfile>";
    }

    /// <summary>A line of nmcli -t -e yes, split on the colons that aren't escaped. Public for tests.</summary>
    public static List<string> NmFields(string line)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length) cur.Append(line[++i]);
            else if (line[i] == ':') { list.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(line[i]);
        }
        list.Add(cur.ToString());
        return list;
    }

    /// <summary>nmcli's list (IN-USE,SSID,SIGNAL,SECURITY). Public for tests.</summary>
    public static List<WifiNetwork> ParseNm(string text, ISet<string> saved) =>
        text.Split('\n').Select(l => NmFields(l.TrimEnd('\r'))).Where(f => f.Count >= 4 && f[1].Length > 0).Select(f => new WifiNetwork(
            f[1], int.TryParse(f[2], out int s) ? s : -1, f[3].Trim() is not ("" or "--" or "OWE"), saved.Contains(f[1]), f[0].Trim() == "*",
            Auth: f[3].Contains("802.1X") ? "enterprise" : f[3].Trim() is "" or "--" ? "open" : f[3] == "WEP" ? "wep" : "psk")).ToList();
}

/// <summary>NetworkManager, as SteamOS and most desktops have it.</summary>
internal static class LinuxWifi
{
    private static (int Code, string Output)? Nm(int ms, params string[] args) => HostShell.Run("nmcli", args, ms);

    public static WifiStatus Status()
    {
        if (Nm(4000, "-t", "-e", "yes", "-f", "TYPE,STATE,CONNECTION", "device") is not { Code: 0 } r) return WifiStatus.None;
        var wifi = r.Output.Split('\n').Select(Wifi.NmFields).Where(f => f.Count >= 3 && f[0] == "wifi").ToList();
        if (wifi.Count == 0) return WifiStatus.None;
        bool on = Nm(3000, "radio", "wifi") is { Code: 0 } radio && radio.Output.Trim() == "enabled";
        if (!wifi.Any(f => f[1].StartsWith("connected", StringComparison.Ordinal))) return new(true, on, null, -1, false);
        var now = List("no").FirstOrDefault(n => n.Connected);
        return new(true, on, now?.Name ?? wifi.First(f => f[1].StartsWith("connected", StringComparison.Ordinal))[2], now?.Signal ?? -1, false);
    }

    private static List<WifiNetwork> List(string rescan) => Wifi.ParseNm(
        Nm(20_000, "-t", "-e", "yes", "-f", "IN-USE,SSID,SIGNAL,SECURITY", "device", "wifi", "list", "--rescan", rescan) is { Code: 0 } r ? r.Output : "", rescan == "no" ? new HashSet<string>() : Saved());

    private static HashSet<string> Saved() => Nm(4000, "-t", "-e", "yes", "-f", "NAME,TYPE", "connection", "show") is { Code: 0 } r
        ? r.Output.Split('\n').Select(Wifi.NmFields).Where(f => f.Count >= 2 && f[1] == "802-11-wireless").Select(f => f[0]).ToHashSet() : [];

    public static (IReadOnlyList<WifiNetwork>, string?) Scan()
    {
        if (Nm(3000, "--version") is not { Code: 0 }) return ([], "This needs NetworkManager (nmcli), which wasn't found");
        var list = List("yes");
        return (list.Count > 0 ? list : List("auto"), null);
    }

    public static string? Join(WifiNetwork n, string? password)
    {
        if (n.Saved && password is null) 
        {
            var up = Nm(35_000, "-w", "25", "connection", "up", "id", n.Name);
            return up is { Code: 0 } ? null : Plain(up);
        }
        // The password through a pipe: not in the process list.
        bool ask = n.Secured && password is not null;
        string[] args = ask ? ["--ask", "-w", "25", "device", "wifi", "connect", n.Name] : ["-w", "25", "device", "wifi", "connect", n.Name];
        var r = HostShell.Run("nmcli", args, 35_000, ask ? password + "\n" : null);
        if (r is { Code: 0 } && Status().Name == n.Name) return null;
        if (!n.Saved) Nm(5000, "connection", "delete", "id", n.Name); // not kept with the wrong password
        return Plain(r);
    }

    private static string Plain((int Code, string Output)? r) =>
        r is null ? "NetworkManager (nmcli) wasn't found"
        : r.Value.Output.Contains("Secrets were required", StringComparison.OrdinalIgnoreCase) || r.Value.Output.Contains("property is invalid", StringComparison.OrdinalIgnoreCase) ? "The password wasn't accepted"
        : r.Value.Output.Contains("No network", StringComparison.OrdinalIgnoreCase) ? "That network isn't in range now"
        : r.Value.Output.Contains("authorized", StringComparison.OrdinalIgnoreCase) ? "This system asks for permission to change networks" : "Couldn't join the network";

    public static string? Leave()
    {
        var device = Nm(4000, "-t", "-f", "DEVICE,TYPE", "device") is { Code: 0 } r ? r.Output.Split('\n').Select(Wifi.NmFields).FirstOrDefault(f => f.Count >= 2 && f[1] == "wifi")?[0] : null;
        return device is not null && Nm(10_000, "device", "disconnect", device) is { Code: 0 } ? null : "Couldn't disconnect";
    }
    public static string? Forget(string name) => Nm(8000, "connection", "delete", "id", name) is { Code: 0 } ? null : "Couldn't forget it";
    public static string? TurnOn(bool on) => Nm(8000, "radio", "wifi", on ? "on" : "off") is { Code: 0 } ? null : "Couldn't change Wi-Fi";
}

internal static class MacWifi
{
    private const string Tool = "/usr/sbin/networksetup";
    private static string? _device;
    public static string? Device()
    {
        if (_device is not null) return _device;
        if (HostShell.Run(Tool, ["-listallhardwareports"], 4000) is not { Code: 0 } r) return null;
        var lines = r.Output.Split('\n');
        int i = Array.FindIndex(lines, l => l.Contains("Wi-Fi") || l.Contains("AirPort"));
        return i >= 0 && i + 1 < lines.Length ? _device = lines[i + 1].Split(':').Last().Trim() : null;
    }

    public static WifiStatus Status()
    {
        if (Device() is not { } d) return WifiStatus.None;
        bool on = HostShell.Run(Tool, ["-getairportpower", d], 4000) is { Code: 0 } p && p.Output.EndsWith("On", StringComparison.Ordinal);
        var link = Diagnostics.LocalLink.Detect();
        bool up = NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == d && n.OperationalStatus == OperationalStatus.Up
            && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork));
        // macOS doesn't give apps the network's name without location access.
        return new(true, on, up ? "Wi-Fi" : null, link.SignalQuality, false);
    }

    public static (IReadOnlyList<WifiNetwork>, string?) Scan()
    {
        if (Device() is not { } d) return ([], "This Mac has no Wi-Fi");
        if (HostShell.Run(Tool, ["-listpreferredwirelessnetworks", d], 6000) is not { Code: 0 } r) return ([], "macOS didn't list its networks");
        return (r.Output.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0).Select(n => new WifiNetwork(n, -1, true, true, false)).ToList(), null);
    }

    public static string? Join(WifiNetwork n, string? password)
    {
        if (Device() is not { } d) return "This Mac has no Wi-Fi";
        // Saved networks only: macOS has the password (one given here would be seen in the process list).
        var r = HostShell.Run(Tool, ["-setairportnetwork", d, n.Name], 30_000);
        return r is { Code: 0, Output: "" } ? null : "Couldn't join it: it may be out of range. System Settings has every network.";
    }
    public static string? Forget(string name) => "Forget networks in System Settings";
    public static string? TurnOn(bool on) => Device() is { } d && HostShell.Run(Tool, ["-setairportpower", d, on ? "on" : "off"], 8000) is { Code: 0 } ? null : "Couldn't change Wi-Fi";
}

/// <summary>Windows' WLAN API (wlanapi.dll), read by offset: the structures are fixed.</summary>
internal static class WindowsWifi
{
    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(uint version, IntPtr r, out uint negotiated, out IntPtr h);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr h, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern int WlanEnumInterfaces(IntPtr h, IntPtr r, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr p);
    [DllImport("wlanapi.dll")] private static extern int WlanScan(IntPtr h, ref Guid i, IntPtr ssid, IntPtr ie, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern int WlanGetAvailableNetworkList(IntPtr h, ref Guid i, uint flags, IntPtr r, out IntPtr list);
    [DllImport("wlanapi.dll")] private static extern int WlanQueryInterface(IntPtr h, ref Guid i, int op, IntPtr r, out uint size, out IntPtr data, IntPtr type);
    [DllImport("wlanapi.dll")] private static extern int WlanSetInterface(IntPtr h, ref Guid i, int op, uint size, byte[] data, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern int WlanConnect(IntPtr h, ref Guid i, ref Params p, IntPtr r);
    [DllImport("wlanapi.dll")] private static extern int WlanDisconnect(IntPtr h, ref Guid i, IntPtr r);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern int WlanDeleteProfile(IntPtr h, ref Guid i, string name, IntPtr r);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern int WlanSetProfile(IntPtr h, ref Guid i, uint flags, string xml, string? security, bool overwrite, IntPtr r, out uint reason);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Params { public int Mode; [MarshalAs(UnmanagedType.LPWStr)] public string Profile; public IntPtr Ssid, Bssids; public int BssType; public uint Flags; }

    private const int Denied = 5, NotFound = 1168;
    private const string NoList = "Windows only shows networks to apps while location is on: turn on location services, and 'Let desktop apps access your location'";

    private static T With<T>(Func<IntPtr, Guid, T> f, T none)
    {
        if (WlanOpenHandle(2, 0, out _, out var h) != 0) return none;
        try
        {
            if (WlanEnumInterfaces(h, 0, out var list) != 0) return none;
            Guid g;
            try { if (Marshal.ReadInt32(list) == 0) return none; g = Marshal.PtrToStructure<Guid>(list + 8); }
            finally { WlanFreeMemory(list); }
            return f(h, g);
        }
        finally { WlanCloseHandle(h, 0); }
    }

    private static string Ssid(IntPtr p) // ULONG length, 32 bytes
    {
        var b = new byte[Math.Clamp(Marshal.ReadInt32(p), 0, 32)];
        Marshal.Copy(p + 4, b, 0, b.Length);
        return Encoding.UTF8.GetString(b);
    }

    /// <summary>The network joined now: its name, its profile's and the signal. Error 5: Windows won't say (location is off).</summary>
    private static (int Error, string? Name, string Profile, int Signal) Current(IntPtr h, Guid g)
    {
        int e = WlanQueryInterface(h, ref g, 7, 0, out _, out var d, 0);
        if (e != 0) return (e, null, "", -1);
        try
        {
            bool connected = Marshal.ReadInt32(d) == 1; // wlan_interface_state_connected
            return (0, connected ? Ssid(d + 520) : null, Marshal.PtrToStringUni(d + 8) ?? "", Marshal.ReadInt32(d + 576));
        }
        finally { WlanFreeMemory(d); }
    }

    private static bool RadioOn(IntPtr h, Guid g)
    {
        if (WlanQueryInterface(h, ref g, 4, 0, out _, out var d, 0) != 0) return true;
        try
        {
            int n = Math.Min(Marshal.ReadInt32(d), 64);
            for (int i = 0; i < n; i++)
                if (Marshal.ReadInt32(d + 4 + i * 12 + 4) != 2 && Marshal.ReadInt32(d + 4 + i * 12 + 8) != 2) return true;
            return n == 0;
        }
        finally { WlanFreeMemory(d); }
    }

    public static WifiStatus Status() => With((h, g) =>
    {
        var c = Current(h, g);
        bool up = NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && n.OperationalStatus == OperationalStatus.Up);
        string? name = c.Error == 0 ? c.Name : c.Error == Denied && up ? "Wi-Fi" : null;
        return new WifiStatus(true, RadioOn(h, g), name, c.Signal, false);
    }, WifiStatus.None);

    public static (IReadOnlyList<WifiNetwork>, string?) Scan() => With<(IReadOnlyList<WifiNetwork>, string?)>((h, g) =>
    {
        if (!RadioOn(h, g)) return ([], null);
        int scan = WlanScan(h, ref g, 0, 0, 0);
        if (scan == 0) Thread.Sleep(3000); // Windows asks drivers to finish within four seconds
        int e = WlanGetAvailableNetworkList(h, ref g, 0, 0, out var list);
        if (e != 0) return ([], e == Denied ? NoList : $"Windows couldn't list networks ({e})");
        try
        {
            var found = new List<WifiNetwork>();
            int n = Marshal.ReadInt32(list);
            for (int i = 0; i < n; i++)
            {
                IntPtr p = list + 8 + i * 628;
                int flags = Marshal.ReadInt32(p + 620);
                string auth = Marshal.ReadInt32(p + 612) switch
                {
                    1 => Marshal.ReadInt32(p + 616) == 0 ? "open" : "wep", 2 => "wep", 4 => "wpa", 7 => "psk", 9 => "sae", 10 => "owe", _ => "enterprise",
                };
                found.Add(new(Ssid(p + 512), Marshal.ReadInt32(p + 604), auth is not ("open" or "owe"), (flags & 2) != 0, (flags & 1) != 0, Marshal.ReadInt32(p + 556) != 0, auth));
            }
            return (found, null);
        }
        finally { WlanFreeMemory(list); }
    }, ([], "This computer has no Wi-Fi"));

    /// <summary>The saved profile for a network (usually, not always, named after it).</summary>
    private static string ProfileFor(IntPtr h, Guid g, string ssid)
    {
        if (WlanGetAvailableNetworkList(h, ref g, 0, 0, out var list) != 0) return ssid;
        try
        {
            int n = Marshal.ReadInt32(list);
            for (int i = 0; i < n; i++)
                if (list + 8 + i * 628 is var p && (Marshal.ReadInt32(p + 620) & 2) != 0 && Ssid(p + 512) == ssid) return Marshal.PtrToStringUni(p) is { Length: > 0 } name ? name : ssid;
            return ssid;
        }
        finally { WlanFreeMemory(list); }
    }

    public static string? Join(WifiNetwork n, string? password) => With<string?>((h, g) =>
    {
        string profile = n.Name;
        bool made = false;
        if (n.Saved && password is null) profile = ProfileFor(h, g, n.Name);
        else
        {
            string xml = Wifi.WindowsProfile(n.Name, n.Auth, password);
            int set = WlanSetProfile(h, ref g, 0, xml, null, true, 0, out _);
            if (set == Denied) set = WlanSetProfile(h, ref g, 2, xml, null, true, 0, out _); // for this user only
            if (set != 0) return set == Denied ? "Windows won't let Vexel change this network" : "Windows didn't take that network's details";
            made = !n.Saved;
        }
        var p = new Params { Mode = 0, Profile = profile, BssType = 1 };
        int e = WlanConnect(h, ref g, ref p, 0);
        bool joined = false;
        // A moment first: the network just left can still read as connected.
        for (int i = 0; e == 0 && !joined && i < 40; i++)
        {
            Thread.Sleep(500);
            var c = Current(h, g);
            joined = c.Error == 0 ? c.Name == n.Name : c.Error == Denied && i > 12 && Status().Connected;
        }
        if (joined) return null;
        if (made) WlanDeleteProfile(h, ref g, profile, 0); // not kept with the wrong password
        return e != 0 ? $"Windows couldn't start joining ({e})" : n.Secured && password is not null ? "Couldn't join: check the password" : "Couldn't join: it may be out of range, or its password has changed";
    }, "This computer has no Wi-Fi");

    public static string? Leave() => With<string?>((h, g) => WlanDisconnect(h, ref g, 0) == 0 ? null : "Couldn't disconnect", "This computer has no Wi-Fi");
    public static string? Forget(string name) => With<string?>((h, g) =>
        WlanDeleteProfile(h, ref g, ProfileFor(h, g, name), 0) switch { 0 or NotFound => null, Denied => "Windows only lets an administrator forget this network", var e => $"Couldn't forget it ({e})" }, "This computer has no Wi-Fi");

    public static string? TurnOn(bool on) => With<string?>((h, g) =>
    {
        int n = 1;
        if (WlanQueryInterface(h, ref g, 4, 0, out _, out var d, 0) == 0) { n = Math.Clamp(Marshal.ReadInt32(d), 1, 64); WlanFreeMemory(d); }
        int bad = 0;
        for (int i = 0; i < n; i++)
        {
            var b = new byte[12]; // WLAN_PHY_RADIO_STATE: index, software, hardware
            BitConverter.GetBytes(i).CopyTo(b, 0); BitConverter.GetBytes(on ? 1 : 2).CopyTo(b, 4);
            if (WlanSetInterface(h, ref g, 4, 12, b, 0) != 0) bad++;
        }
        return bad < n ? null : "Windows wouldn't change Wi-Fi (airplane mode, or a switch on the device)";
    }, "This computer has no Wi-Fi");
}
