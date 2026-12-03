namespace XStream.Core.Handheld;

/// <summary>
/// The handheld's lights (round the sticks): one colour, or off. Kept per game like the rest. Legion Go, Go S and Go 2 and
/// the MSI Claw: their controllers' own commands, as hhd and Handheld Companion send them.
/// ROG Ally on Windows and Linux: the controller's own commands over its vendor HID interface (as hhd and Handheld
/// Companion send them); Linux kernels with an LED driver for it: its /sys/class/leds files instead.
/// </summary>
public interface ILighting
{
    string Method { get; }
    ControlState State { get; }
    /// <summary>"#RRGGBB", or "off".</summary>
    Task<string?> SetAsync(string color);
    Task<string?> SetUpAsync();
}

public static class Lighting
{
    /// <summary>The swatches the quick menu offers (name, colour).</summary>
    public static readonly IReadOnlyList<(string Name, string Color)> Swatches =
    [
        ("Off", "off"), ("White", "#FFFFFF"), ("Green", "#3DDC97"), ("Blue", "#2F7BFF"),
        ("Purple", "#9B4DFF"), ("Red", "#FF2D3C"), ("Orange", "#FF8A1F"),
    ];

    public static ILighting? For(HandheldDevice? device)
    {
        if (device is null) return null;
        if (OperatingSystem.IsMacOS()) return Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 } ? new PretendLighting() : null;
        if (OperatingSystem.IsLinux() && SysfsLighting.Find() is { } leds) return leds;
        if (device.Maker == HandheldMaker.Asus) return new AllyLighting();
        if (device.Maker == HandheldMaker.Lenovo) return new HidLighting("Legion controller", device.Name == "Legion Go S" ? VendorHid.LegionGoS : VendorHid.LegionGo, (c, _) => device.Name == "Legion Go S" ? GoSPackets(c) : GoPackets(c));
        if (device.Maker == HandheldMaker.Msi) return new HidLighting("MSI Claw controller", VendorHid.Claw, (c, v) => [ClawPacket(c, v)]);
        return null;
    }

    /// <summary>
    /// Legion Go and Go 2: each controller's third light profile as one solid colour, chosen and turned on (as hhd and
    /// Handheld Companion send it). Public for tests.
    /// </summary>
    public static IReadOnlyList<byte[]> GoPackets(string color)
    {
        static byte[] Pad(params byte[] b) { var p = new byte[64]; b.CopyTo(p, 0); return p; }
        byte[] sides = [3, 4];
        if (Parse(color) is not { } c) return sides.Select(s => Pad(0x05, 0x06, 0x70, 0x02, s, 0x00, 0x01)).ToList();
        return
        [
            .. sides.Select(s => Pad(0x05, 0x0C, 0x72, 0x01, s, 0x01, c.R, c.G, c.B, 63, 0, 0x03, 0x01)),
            .. sides.Select(s => Pad(0x05, 0x06, 0x73, 0x02, s, 0x03, 0x01)),
            .. sides.Select(s => Pad(0x05, 0x06, 0x70, 0x02, s, 0x01, 0x01)),
        ];
    }

    /// <summary>Legion Go S: the same idea, in its own commands (after a 0: its reports have no number). Public for tests.</summary>
    public static IReadOnlyList<byte[]> GoSPackets(string color)
    {
        static byte[] Pad(params byte[] b) { var p = new byte[65]; b.CopyTo(p, 1); return p; }
        return Parse(color) is { } c
            ? [Pad(0x04, 0x06, 0x01), Pad(0x10, 0x02, 0x03), Pad(0x10, 0x05, 0x00, c.R, c.G, c.B, 63, 63)]
            : [Pad(0x04, 0x06, 0x00)];
    }

    /// <summary>MSI Claw: nine lights in one write, at the place its firmware keeps them. Public for tests.</summary>
    public static byte[] ClawPacket(string color, ushort firmware)
    {
        int major = firmware >> 8;
        bool later = major == 1 && firmware >= 0x0166 || major == 2 && firmware >= 0x0217 || major >= 3;
        var c = Parse(color);
        var p = new byte[64];
        byte[] head = [0x0F, 0x00, 0x00, 0x3C, 0x21, 0x01, later ? (byte)0x02 : (byte)0x01, later ? (byte)0x4A : (byte)0xFA, 0x20, 0x00, 0x01, 0x09, 0x03, c is null ? (byte)0 : (byte)100];
        head.CopyTo(p, 0);
        if (c is { } v) for (int i = 0; i < 9; i++) (p[14 + i * 3], p[15 + i * 3], p[16 + i * 3]) = (v.R, v.G, v.B);
        return p;
    }

    /// <summary>"#3DDC97" → (61, 220, 151); "off" → null. Public for tests.</summary>
    public static (byte R, byte G, byte B)? Parse(string color) =>
        color.Length == 7 && color[0] == '#' && int.TryParse(color.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out int v)
            ? ((byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;

    /// <summary>
    /// The ROG Ally's packets: the lights' power on, hello, brightness (0-3), one static colour on every zone, then set and
    /// apply. Sent as the light channel's (0x5D, which Windows' driver wants: G-Helper, Handheld Companion) and as the
    /// settings channel's (0x5A: hhd on Linux); an interface only takes its own. Public for tests.
    /// </summary>
    public static IReadOnlyList<byte[]> AllyPackets(string color)
    {
        var all = new List<byte[]> { AllyHid.Report(0x5A, 0xD1, 0x09, 0x01, 0x0F) };
        foreach (byte id in (byte[])[0x5A, 0x5D])
        {
            all.Add(AllyHid.Report([id, .. "ASUS Tech.Inc."u8]));
            if (Parse(color) is not { } c) { all.Add(AllyHid.Report(id, 0xBA, 0xC5, 0xC4, 0x00)); continue; }
            all.Add(AllyHid.Report(id, 0xBA, 0xC5, 0xC4, 0x03));
            all.Add(AllyHid.Report(id, 0xB3, 0x00, 0x00, c.R, c.G, c.B));
            all.Add(AllyHid.Report(id, 0xB5));
            all.Add(AllyHid.Report(id, 0xB4));
        }
        return all;
    }
}

internal sealed class PretendLighting : ILighting
{
    public string Method => "pretend";
    public ControlState State => ControlState.Ready;
    public Task<string?> SetAsync(string color) => Task.FromResult<string?>(null);
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);
}

/// <summary>ROG Ally (Windows, and Linux without the LED driver): the controller's own commands.</summary>
internal sealed class AllyLighting : ILighting
{
    public string Method => "ROG Ally controller";
    public ControlState State => ControlState.Ready;
    public Task<string?> SetUpAsync() => OperatingSystem.IsLinux() ? LinuxPowerSetup.RunAsync() : Task.FromResult<string?>(null);
    public Task<string?> SetAsync(string color) => Task.Run(() => AllyHid.Write(Lighting.AllyPackets(color), "the colour"));
}

/// <summary>Legion Go and MSI Claw: their controllers' own commands.</summary>
internal sealed class HidLighting(string method, VendorHid.Model model, Func<string, ushort, IReadOnlyList<byte[]>> packets) : ILighting
{
    public string Method => method;
    public ControlState State => ControlState.Ready;
    public Task<string?> SetUpAsync() => OperatingSystem.IsLinux() ? LinuxPowerSetup.RunAsync() : Task.FromResult<string?>(null);
    public Task<string?> SetAsync(string color) => Task.Run(() => VendorHid.Write(model, v => packets(color, v), "the colour"));
}

/// <summary>Linux: an RGB LED the kernel drives (multi_intensity), e.g. the ROG Ally's sticks with the asus-ally driver.</summary>
internal sealed class SysfsLighting(IReadOnlyList<string> dirs) : ILighting
{
    public string Method => "Linux LEDs";
    private bool? _writable;
    public ControlState State => (_writable ??= dirs.All(d => HostShell.CanWrite(Path.Combine(d, "multi_intensity")) && HostShell.CanWrite(Path.Combine(d, "brightness"))))
        ? ControlState.Ready : ControlState.NeedsSetup;
    public async Task<string?> SetUpAsync() { var e = await LinuxPowerSetup.RunAsync(); _writable = null; return e; }

    public Task<string?> SetAsync(string color) => Task.Run(() =>
    {
        foreach (var d in dirs)
        {
            var c = Lighting.Parse(color);
            if (c is { } rgb)
            {
                // One "R G B" per channel group the LED has (multi_index: "red green blue" repeated per zone).
                int groups = Math.Max(1, (HostShell.Read(Path.Combine(d, "multi_index")) ?? "red green blue").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / 3);
                string values = string.Join(' ', Enumerable.Repeat($"{rgb.R} {rgb.G} {rgb.B}", groups));
                if (HostShell.Write(Path.Combine(d, "multi_intensity"), values) is { } e1) { _writable = null; return e1; }
            }
            string max = HostShell.Read(Path.Combine(d, "max_brightness"))?.Trim() ?? "255";
            if (HostShell.Write(Path.Combine(d, "brightness"), c is null ? "0" : max) is { } e2) { _writable = null; return e2; }
        }
        return (string?)null;
    });

    public static SysfsLighting? Find()
    {
        var dirs = HostShell.Glob("/sys/class/leds/*/multi_intensity").Select(Path.GetDirectoryName)
            .Where(d => d is not null && (d.Contains("joystick", StringComparison.OrdinalIgnoreCase) || d.Contains("ally", StringComparison.OrdinalIgnoreCase)
                || d.Contains(":rgb:", StringComparison.OrdinalIgnoreCase)) && !d.Contains("kbd", StringComparison.OrdinalIgnoreCase))
            .Select(d => d!).ToList();
        return dirs.Count > 0 ? new SysfsLighting(dirs) : null;
    }
}
