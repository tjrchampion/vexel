using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>A handheld controller's own HID interface: opened by its maker, models and usage, shared with everything else.</summary>
internal static class VendorHid
{
    private const string Lib = "SDL2";
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public IntPtr Path;
        public ushort Vendor, Product;
        public IntPtr Serial;
        public ushort Release;
        public IntPtr Manufacturer, ProductName;
        public ushort UsagePage, Usage;
        public int Interface, Class, Subclass, Protocol;
        public IntPtr Next;
    }
    [DllImport(Lib)] private static extern int SDL_hid_init();
    [DllImport(Lib)] private static extern IntPtr SDL_hid_enumerate(ushort vendor, ushort product);
    [DllImport(Lib)] private static extern void SDL_hid_free_enumeration(IntPtr devs);
    [DllImport(Lib)] private static extern IntPtr SDL_hid_open_path(IntPtr path, int exclusive);
    [DllImport(Lib)] private static extern int SDL_hid_set_nonblocking(IntPtr dev, int nonblock);
    [DllImport(Lib)] private static extern int SDL_hid_read(IntPtr dev, byte[] data, nuint length);
    [DllImport(Lib)] private static extern int SDL_hid_write(IntPtr dev, byte[] data, nuint length);
    [DllImport(Lib)] private static extern void SDL_hid_close(IntPtr dev);
    static VendorHid() => Native.NativeLibs.Ensure();

    /// <summary>Which interface: usage page and usage, where the system says (Linux may not: 0 fits).</summary>
    public sealed record Model(ushort Vendor, ushort[] Products, (ushort Page, ushort Usage)[] Usages);
    public static readonly Model LegionGo = new(0x17EF, [0x6182, 0x6183, 0x6184, 0x6185, 0x61EB, 0x61EC, 0x61ED, 0x61EE], [(0xFFA0, 1)]);
    public static readonly Model LegionGoS = new(0x1A86, [0xE310, 0xE311], [(0xFFA0, 1)]);
    public static readonly Model Claw = new(0x0DB0, [0x1901, 0x1902, 0x1903], [(0xFFA0, 1), (0xFFF0, 0x40), (0xFF00, 0), (0x0001, 5)]);
    public static readonly Model Deck = new(0x28DE, [0x1205], []);

    /// <summary>Every interface of a model that opens, with the controller's firmware version. Reading never waits.</summary>
    public static List<(IntPtr Dev, ushort Release)> Open(Model m)
    {
        var list = new List<(IntPtr, ushort)>();
        if (SDL_hid_init() != 0) return list;
        foreach (var product in m.Products)
        {
            var all = SDL_hid_enumerate(m.Vendor, product);
            try
            {
                for (var p = all; p != IntPtr.Zero;)
                {
                    var i = Marshal.PtrToStructure<Info>(p);
                    bool fits = m.Usages.Length == 0 || i.UsagePage == 0 || m.Usages.Any(u => u.Page == i.UsagePage && (u.Usage == 0 || u.Usage == i.Usage));
                    if (fits && SDL_hid_open_path(i.Path, 0) is var dev && dev != IntPtr.Zero)
                    {
                        SDL_hid_set_nonblocking(dev, 1);
                        list.Add((dev, i.Release));
                    }
                    p = i.Next;
                }
            }
            finally { if (all != IntPtr.Zero) SDL_hid_free_enumeration(all); }
        }
        return list;
    }

    public static int Read(IntPtr dev, byte[] buf) => SDL_hid_read(dev, buf, (nuint)buf.Length);
    public static void Close(IntPtr dev) => SDL_hid_close(dev);

    /// <summary>Sends reports, a moment apart, to whichever interface takes them. Null when one did, else why not.</summary>
    public static string? Write(Model m, Func<ushort, IReadOnlyList<byte[]>> reports, string what)
    {
        try
        {
            var open = Open(m);
            bool taken = false;
            foreach (var (dev, release) in open)
            {
                int ok = 0;
                var all = reports(release);
                foreach (var r in all) { if (SDL_hid_write(dev, r, (nuint)r.Length) >= 0) ok++; Thread.Sleep(10); }
                AllyHid.Log?.Invoke($"HID {m.Vendor:X4} {release:X4}: {what}: {ok} of {all.Count} taken");
                taken |= ok == all.Count;
                Close(dev);
            }
            return taken ? null : open.Count > 0 ? $"The controller refused {what}"
                : OperatingSystem.IsLinux() ? "Couldn't open the controller: run Vexel's one-time setup (Allow Vexel to set it)" : "Couldn't find the controller";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return "SDL is too old to talk to the controller"; }
    }
}

/// <summary>Reads a model's reports as they come, shared; opened again every few seconds while it isn't there.</summary>
internal sealed class VendorReader(VendorHid.Model model) : IDisposable
{
    private readonly List<IntPtr> _devices = [];
    private readonly byte[] _buf = new byte[64];
    private long _retryAt;
    private bool _broken;

    /// <summary>Hands over every report waiting. True while the controller's open.</summary>
    public bool Poll(Action<byte[], int> report)
    {
        if (_broken) return false;
        try
        {
            if (_devices.Count == 0)
            {
                if (Environment.TickCount64 < _retryAt) return false;
                _retryAt = Environment.TickCount64 + 5000;
                _devices.AddRange(VendorHid.Open(model).Select(d => d.Dev));
            }
            foreach (var dev in _devices.ToArray())
                for (int i = 0; i < 64; i++)
                {
                    int n = VendorHid.Read(dev, _buf);
                    if (n < 0) { VendorHid.Close(dev); _devices.Remove(dev); break; }
                    if (n == 0) break;
                    report(_buf, n);
                }
            return _devices.Count > 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { _broken = true; return false; }
    }

    public void Dispose()
    {
        foreach (var d in _devices) try { VendorHid.Close(d); } catch { }
        _devices.Clear();
    }
}

/// <summary>
/// What the Legion Go's and Go S's controllers report, as hhd and Handheld Companion read it: the two Legion buttons and
/// the back buttons (as paddles: right, left, right, left).
/// </summary>
public static class LegionReports
{
    /// <summary>Go, Go 2 (report type 74). Null: another report. Public for tests.</summary>
    public static (bool L, bool R, byte Back)? Go(ReadOnlySpan<byte> r)
    {
        if (r.Length < 24 || r[2] != 0x74) return null;
        byte b = r[20];
        return ((r[18] & 0x80) != 0, (r[18] & 0x40) != 0, (byte)(((b & 0x20) != 0 ? 1 : 0) | ((b & 0x80) != 0 ? 2 : 0) | ((b & 0x04) != 0 ? 4 : 0) | ((b & 0x40) != 0 ? 8 : 0)));
    }

    /// <summary>Go S (a report with no number). Null: another report. Public for tests.</summary>
    public static (bool L, bool R, byte Back)? GoS(ReadOnlySpan<byte> r) =>
        r.Length is < 14 or > 33 ? null : ((r[0] & 1) != 0, (r[0] & 2) != 0, (byte)(((r[2] & 2) != 0 ? 1 : 0) | ((r[2] & 1) != 0 ? 2 : 0)));
}

/// <summary>Tells taps from holds for buttons whose firmware doesn't: a tap counts when it's let go, a hold once it's long enough.</summary>
public sealed class TapTiming
{
    public const int HoldMs = 500;
    private readonly long[] _down = [-1, -1];

    /// <summary>Public for tests.</summary>
    public ButtonPress Feed(int button, bool down, long now)
    {
        ref long at = ref _down[button];
        if (down)
        {
            if (at == -1) at = now;
            else if (at >= 0 && now - at >= HoldMs) { at = -2; return ButtonPress.Long; } // once
            return ButtonPress.None;
        }
        bool tap = at >= 0;
        at = -1;
        return tap ? ButtonPress.Short : ButtonPress.None;
    }
}
