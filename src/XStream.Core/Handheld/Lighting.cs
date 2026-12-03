namespace XStream.Core.Handheld;

/// <summary>
/// The handheld's lights (the ROG Ally's rings round the sticks): one colour, or off. Kept per game like the rest.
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
        return null;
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
