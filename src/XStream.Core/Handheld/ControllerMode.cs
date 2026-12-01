namespace XStream.Core.Handheld;

/// <summary>
/// The ROG Ally's controller mode, as Armoury Crate's Command Center has it: Gamepad (a normal controller), Desktop
/// (the controller becomes a mouse and keyboard: right stick moves the pointer, triggers click), or Auto (Vexel picks:
/// Gamepad while a game plays or Vexel is in front, Desktop otherwise). Kept per game like the rest.
/// </summary>
public static class ControllerMode
{
    public const string Gamepad = "gamepad", Desktop = "desktop", Auto = "auto";
    public static readonly IReadOnlyList<(string Name, string Value)> Choices = [("Gamepad", Gamepad), ("Auto", Auto), ("Desktop", Desktop)];

    /// <summary>Can Vexel switch this handheld's controller mode? (The ROG Ally family, Windows and Linux.)</summary>
    public static bool Supported(HandheldDevice? d) =>
        d?.Maker == HandheldMaker.Asus && (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 });

    /// <summary>What Auto means right now.</summary>
    public static string Resolve(string mode, bool playing, bool vexelInFront) =>
        mode != Auto ? mode : playing || vexelInFront ? Gamepad : Desktop;

    /// <summary>The Ally's reports: the mode (1 gamepad, 3 mouse), then commit. Public for tests.</summary>
    public static IReadOnlyList<byte[]> AllyPackets(string mode) =>
    [
        AllyHid.Report(0x5A, 0xD1, 0x01, 0x01, mode == Desktop ? (byte)0x03 : (byte)0x01),
        AllyHid.Report(0x5A, 0xD1, 0x0A, 0x01),
    ];

    /// <summary>Switches it (Gamepad or Desktop). Null when it worked, else why not.</summary>
    public static Task<string?> SetAsync(string mode)
    {
        if (OperatingSystem.IsMacOS()) return Task.FromResult<string?>(null); // pretending, for previews
        return Task.Run(() => AllyHid.Write(AllyPackets(mode), "the controller mode"));
    }
}
