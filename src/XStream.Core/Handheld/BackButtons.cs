using XStream.Core.Input;

namespace XStream.Core.Handheld;

/// <summary>
/// A handheld's own back buttons, which aren't part of the controller games see. The Steam Deck and Legion Go report them
/// in their vendor HID reports, which are only read (Steam and the maker's software still get them). A ROG Ally's do
/// nothing the system can see until they're set to keys: <see cref="SetAllyAsync"/>, only when you ask for it.
/// They appear as paddles 1-4. Others can be set to a key in the maker's own software.
/// </summary>
public sealed class BackButtons : IDisposable
{
    private readonly HandheldMaker? _maker = HandheldDevice.Current?.Maker;
    private readonly Func<bool> _ally;
    private VendorReader? _reader;
    private byte _held;
    private readonly long[] _seen = new long[2];

    /// <param name="ally">Is a ROG Ally's M1 and M2 set to keys?</param>
    public BackButtons(Func<bool> ally) => _ally = ally;

    /// <summary>Their names on this handheld, as paddles 1-4 (null: numbered).</summary>
    public static IReadOnlyList<string>? Names => HandheldDevice.Current?.Maker switch
    {
        HandheldMaker.Asus => ["M1", "M2"],
        HandheldMaker.Valve => ["R4", "L4", "R5", "L5"],
        HandheldMaker.Lenovo => HandheldDevice.Current.Name == "Legion Go S" ? ["Y2", "Y1"] : ["Y3", "Y1", "M3", "Y2"],
        _ => null,
    };

    /// <summary>The ones held now (bit 0: paddle 1).</summary>
    public byte Read()
    {
        if (_maker is HandheldMaker.Asus) return OperatingSystem.IsWindows() && _ally() ? Ally() : (byte)0;
        if (_maker is not (HandheldMaker.Valve or HandheldMaker.Lenovo) || OperatingSystem.IsMacOS()) return 0;
        bool goS = HandheldDevice.Current?.Name == "Legion Go S";
        _reader ??= new VendorReader(_maker == HandheldMaker.Valve ? VendorHid.Deck : goS ? VendorHid.LegionGoS : VendorHid.LegionGo);
        bool open = _reader.Poll((r, n) =>
        {
            var held = _maker == HandheldMaker.Valve ? Deck(r.AsSpan(0, n)) : (goS ? LegionReports.GoS(r.AsSpan(0, n)) : LegionReports.Go(r.AsSpan(0, n)))?.Back;
            if (held is { } h) _held = h;
        });
        return open ? _held : (byte)0;
    }

    /// <summary>A Steam Deck state report (01 00 09 …): R4, L4, R5, L5 as SDL's driver reads them. Null: another report. Public for tests.</summary>
    public static byte? Deck(ReadOnlySpan<byte> r)
    {
        if (r.Length < 16 || r[0] != 1 || r[1] != 0 || r[2] != 9) return null;
        uint low = BitConverter.ToUInt32(r[8..]), high = BitConverter.ToUInt32(r[12..]);
        return (byte)(((high & 0x400) != 0 ? 1 : 0) | ((high & 0x200) != 0 ? 2 : 0) | ((low & 0x10000) != 0 ? 4 : 0) | ((low & 0x8000) != 0 ? 8 : 0));
    }

    /// <summary>M1 is F18, M2 F17. Held, some Allys repeat the key, so it's only let go once it stays up a moment.</summary>
    private byte Ally()
    {
        long now = Environment.TickCount64;
        if (GlobalKeys.Down(109)) _seen[0] = now; // F18
        if (GlobalKeys.Down(108)) _seen[1] = now; // F17
        return (byte)((_seen[0] > 0 && now - _seen[0] < 200 ? 1 : 0) | (_seen[1] > 0 && now - _seen[1] < 200 ? 2 : 0));
    }

    /// <summary>Does this handheld need its back buttons set to keys first (ROG Ally, Windows)?</summary>
    public static bool NeedsSetting => HandheldDevice.Current?.Maker == HandheldMaker.Asus
        && (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 });

    /// <summary>The Ally's M1/M2 report: F18 and F17, or the factory setting (as Handheld Companion sends them). Public for tests.</summary>
    public static IReadOnlyList<byte[]> AllyPackets(bool keys)
    {
        var p = AllyHid.Report(0x5A, 0xD1, 0x02, 0x08, 0x2C);
        p[5] = 0x02; p[7] = keys ? (byte)0x28 : (byte)0x8E;
        if (!keys) { p[16] = 0x02; p[18] = 0x8E; }
        p[27] = 0x02; p[29] = keys ? (byte)0x30 : (byte)0x8F;
        return [p, AllyHid.Report(0x5A, 0xD1, 0x0F, 0x20)];
    }

    public static Task<string?> SetAllyAsync(bool keys) => OperatingSystem.IsWindows()
        ? Task.Run(() => AllyHid.Write(AllyPackets(keys), "the back buttons")) : Task.FromResult<string?>(null);

    public void Dispose() => _reader?.Dispose();
}
