namespace XStream.Core.Handheld;

/// <summary>Who made a handheld: decides how its power limit is set.</summary>
public enum HandheldMaker { Valve, Asus, Lenovo, Msi, AyaNeo, Gpd, OneXPlayer, Zotac, Ayn, Other }

public enum CpuMaker { Unknown, Amd, Intel, Apple }

/// <summary>
/// A gaming handheld Vexel recognises, with the power limits that suit it (watts): the Steam Deck, ROG Ally / Ally X /
/// Xbox Ally, Legion Go / Go S / Go 2, MSI Claw, AyaNeo, GPD, OneXPlayer, Zotac Zone and Ayn Loki. Recognised from the
/// firmware's maker and model names (DMI on Linux, the BIOS registry key on Windows).
/// </summary>
public sealed record HandheldDevice(string Name, HandheldMaker Maker, CpuMaker Cpu, int MinWatts, int MaxWatts, int DefaultWatts)
{
    private static readonly Lazy<HandheldDevice?> Detected = new(() => Identify(DmiInfo.Read()));

    /// <summary>This computer, if it's a handheld (null on a desktop, a laptop or a Mac).</summary>
    public static HandheldDevice? Current => Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 } fake
        ? Identify(new DmiInfo(fake, fake, fake, fake, CpuMaker.Amd)) // for trying the menu on another computer
        : Detected.Value;

    /// <summary>Which handheld these firmware names belong to (null: not a handheld Vexel knows).</summary>
    public static HandheldDevice? Identify(DmiInfo d)
    {
        bool Has(string s, string what) => s.Contains(what, StringComparison.OrdinalIgnoreCase);
        bool Any(string what) => Has(d.Vendor, what) || Has(d.Product, what) || Has(d.Board, what) || Has(d.Version, what);
        var cpu = d.Cpu;

        if (Has(d.Vendor, "Valve") || Has(d.Board, "Jupiter") || Has(d.Board, "Galileo"))
            return new("Steam Deck" + (Has(d.Board, "Galileo") ? " OLED" : ""), HandheldMaker.Valve, CpuMaker.Amd, 3, 15, 15);
        if (Any("Ally") && (Has(d.Vendor, "ASUS") || Any("ROG") || Any("RC71") || Any("RC72") || Any("RC73")))
        {
            if (Any("RC73YA")) return new("ROG Xbox Ally", HandheldMaker.Asus, CpuMaker.Amd, 6, 20, 13);
            if (Any("RC73XA")) return new("ROG Xbox Ally X", HandheldMaker.Asus, CpuMaker.Amd, 7, 35, 17);
            if (Any("RC72")) return new("ROG Ally X", HandheldMaker.Asus, CpuMaker.Amd, 7, 30, 17);
            return new("ROG Ally", HandheldMaker.Asus, CpuMaker.Amd, 7, 30, 15);
        }
        if (Has(d.Vendor, "LENOVO") && (Any("Legion Go") || Any("83E1") || Any("83L3") || Any("83N6") || Any("83Q2") || Any("83Q3") || Any("83N0") || Any("83N1")))
        {
            string name = Any("Go S") || Any("83L3") || Any("83N6") || Any("83Q2") || Any("83Q3") ? "Legion Go S"
                : Any("83N0") || Any("83N1") || Any("Go 2") ? "Legion Go 2" : "Legion Go";
            return new(name, HandheldMaker.Lenovo, CpuMaker.Amd, 5, 30, 15);
        }
        if (Has(d.Vendor, "Micro-Star") || Has(d.Vendor, "MSI"))
            if (Any("Claw"))
            {
                bool amd = cpu == CpuMaker.Amd || Any("Claw A8");
                return new(Any("Claw 8") ? "MSI Claw 8" : Any("Claw 7") ? "MSI Claw 7" : Any("Claw A8") ? "MSI Claw A8" : "MSI Claw",
                    HandheldMaker.Msi, amd ? CpuMaker.Amd : CpuMaker.Intel, 8, 30, 17);
            }
        if (Has(d.Vendor, "AYANEO") || Has(d.Vendor, "AYA NEO") || Has(d.Vendor, "AYADEVICE"))
            return new("AYANEO " + Tidy(d.Product), HandheldMaker.AyaNeo, cpu == CpuMaker.Unknown ? CpuMaker.Amd : cpu, 5, 28, 15);
        if (Has(d.Vendor, "GPD") && (Any("G1618") || Any("G1617") || Any("G1619") || Any("WIN")))
            return new(Any("G1618") ? "GPD Win 4" : Any("G1617") ? "GPD Win Max 2" : Any("G1619") ? "GPD Win Mini" : "GPD " + Tidy(d.Product),
                HandheldMaker.Gpd, cpu == CpuMaker.Unknown ? CpuMaker.Amd : cpu, 5, 28, 15);
        if (Has(d.Vendor, "ONE-NETBOOK") || Any("ONEXPLAYER"))
            return new("OneXPlayer " + Tidy(d.Product), HandheldMaker.OneXPlayer, cpu == CpuMaker.Unknown ? CpuMaker.Amd : cpu, 5, 30, 15);
        if (Has(d.Vendor, "ZOTAC") && (Any("G0A1W") || Any("ZONE")))
            return new("Zotac Zone", HandheldMaker.Zotac, CpuMaker.Amd, 5, 30, 15);
        if (string.Equals(d.Vendor.Trim(), "ayn", StringComparison.OrdinalIgnoreCase) || Any("Loki"))
            return new("Ayn " + Tidy(d.Product), HandheldMaker.Ayn, cpu == CpuMaker.Unknown ? CpuMaker.Amd : cpu, 5, 30, 15);
        return null;
    }

    private static string Tidy(string s) => s.Trim() is { Length: > 0 } t ? t : "handheld";
}

/// <summary>The firmware's own names for this computer (what a handheld is recognised by).</summary>
public sealed record DmiInfo(string Vendor, string Product, string Board, string Version, CpuMaker Cpu)
{
    public static DmiInfo Read()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                static string R(string f) { try { return File.ReadAllText("/sys/class/dmi/id/" + f).Trim(); } catch { return ""; } }
                return new(R("sys_vendor"), R("product_name"), R("board_name"), R("product_version"), LinuxCpu());
            }
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
                string S(string n) => k?.GetValue(n) as string ?? "";
                var id = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
                var cpu = id.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? CpuMaker.Amd
                    : id.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? CpuMaker.Intel : CpuMaker.Unknown;
                return new(S("SystemManufacturer"), S("SystemProductName"), S("BaseBoardProduct"), S("SystemVersion"), cpu);
            }
        }
        catch { /* not a handheld then */ }
        return new("", "", "", "", OperatingSystem.IsMacOS() ? CpuMaker.Apple : CpuMaker.Unknown);
    }

    private static CpuMaker LinuxCpu()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                if (!line.StartsWith("vendor_id", StringComparison.Ordinal)) continue;
                return line.Contains("AMD") ? CpuMaker.Amd : line.Contains("Intel") ? CpuMaker.Intel : CpuMaker.Unknown;
            }
        }
        catch { }
        return CpuMaker.Unknown;
    }
}
