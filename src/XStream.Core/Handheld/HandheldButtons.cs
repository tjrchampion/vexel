using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// A handheld's own extra buttons, which aren't part of its controller: on the ROG Ally and Ally X, the Armoury Crate
/// and Command Center buttons beside the screen. Read from the device's vendor HID interface through SDL's HIDAPI,
/// shared (Armoury Crate still sees them too). Polled by the controller navigator; true when one was just pressed.
/// Only when you turn it on (Settings, or the quick menu): then <see cref="SendMakerAppAway"/> keeps Armoury Crate from
/// covering Vexel's menu.
/// Other handhelds' buttons (Legion Go's Legion buttons, MSI Claw's) aren't read yet: the Xbox button or both sticks
/// pressed in open Vexel's menu there.
/// </summary>
public sealed class HandheldButtons : IDisposable
{
    private const string Lib = "SDL2";
    private const ushort AsusVendor = 0x0B05;
    private static readonly ushort[] AllyProducts = [0x1ABE, 0x1B4C];
    /// <summary>Report 0x5A codes: the Armoury Crate (ROG) button, and Command Center.</summary>
    internal const byte ArmouryCrate = 0x38, CommandCenter = 0xA6;

    [StructLayout(LayoutKind.Sequential)]
    private struct HidInfo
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
    [DllImport(Lib)] private static extern void SDL_hid_close(IntPtr dev);

    private readonly List<IntPtr> _devices = [];
    private readonly byte[] _buf = new byte[64];
    private readonly Action<string>? _log;
    private long _retryAt;
    private bool _broken;

    static HandheldButtons() => XStream.Core.Native.NativeLibs.Ensure();
    public HandheldButtons(Action<string>? log = null) => _log = log;

    /// <summary>Is this a handheld whose buttons Vexel reads?</summary>
    public static bool Supported(HandheldDevice? d) => d?.Maker == HandheldMaker.Asus
        && (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 }); // a Mac pretending, for previews

    /// <summary>True if the menu button was pressed since the last poll.</summary>
    public bool Poll()
    {
        if (_broken) return false;
        try
        {
            if (_devices.Count == 0)
            {
                if (Environment.TickCount64 < _retryAt) return false;
                _retryAt = Environment.TickCount64 + 5000;
                Open();
                if (_devices.Count == 0) return false;
            }
            bool pressed = false;
            foreach (var dev in _devices.ToList())
            {
                for (int i = 0; i < 16; i++)
                {
                    int n = SDL_hid_read(dev, _buf, (nuint)_buf.Length);
                    if (n < 0) { SDL_hid_close(dev); _devices.Remove(dev); break; }
                    if (n == 0) break;
                    if (IsMenuPress(_buf.AsSpan(0, n))) pressed = true;
                }
            }
            return pressed;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _broken = true; // SDL older than 2.0.18: no HIDAPI functions
            return false;
        }
    }

    /// <summary>One input report: the ROG Ally sends 0x5A then the key's code when one of its own buttons is pressed.</summary>
    public static bool IsMenuPress(ReadOnlySpan<byte> report) =>
        report.Length >= 2 && report[0] == 0x5A && report[1] is ArmouryCrate or CommandCenter;

    private void Open()
    {
        if (SDL_hid_init() != 0) return;
        foreach (var product in AllyProducts)
        {
            var list = SDL_hid_enumerate(AsusVendor, product);
            try
            {
                for (var p = list; p != IntPtr.Zero;)
                {
                    var info = Marshal.PtrToStructure<HidInfo>(p);
                    // Windows says which collection is the vendor one; Linux (hidraw) doesn't always, so every interface is read.
                    if (info.UsagePage is 0xFF31 or 0 && SDL_hid_open_path(info.Path, 0) is var dev && dev != IntPtr.Zero)
                    {
                        SDL_hid_set_nonblocking(dev, 1);
                        _devices.Add(dev);
                    }
                    p = info.Next;
                }
            }
            finally { if (list != IntPtr.Zero) SDL_hid_free_enumeration(list); }
        }
        if (_devices.Count > 0) _log?.Invoke($"Handheld buttons: reading {_devices.Count} ROG Ally interface(s)");
    }

    /// <summary>
    /// Windows: for a couple of seconds after the button, if the maker's app (Armoury Crate, its Command Center) comes to
    /// the front, it's minimised so Vexel's menu stays on top. Nothing is closed or changed in its settings.
    /// </summary>
    public static void SendMakerAppAway(Action bringVexelBack)
    {
        if (!OperatingSystem.IsWindows()) return;
        Task.Run(async () =>
        {
            var until = Environment.TickCount64 + 2500;
            while (Environment.TickCount64 < until)
            {
                await Task.Delay(100);
                try
                {
                    var fg = GetForegroundWindow();
                    if (fg == IntPtr.Zero || GetWindowThreadProcessId(fg, out uint pid) == 0) continue;
                    using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                    if (!IsMakerApp(p.ProcessName)) continue;
                    ShowWindow(fg, 6); // minimise
                    bringVexelBack();
                }
                catch { /* gone, or not ours to look at */ }
            }
        });
    }

    /// <summary>The maker's button app: ASUS Armoury Crate (and its SE and Command Center parts). Public for tests.</summary>
    public static bool IsMakerApp(string process) =>
        process.StartsWith("ArmouryCrate", StringComparison.OrdinalIgnoreCase) || process.Equals("CommandCenter", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    public void Dispose()
    {
        foreach (var d in _devices) try { SDL_hid_close(d); } catch { }
        _devices.Clear();
    }
}
