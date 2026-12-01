using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// Commands to the ROG Ally's controller (lights, controller mode): 64-byte reports with id 0x5A written to its vendor
/// HID interface (usage page 0xFF31) through SDL's HIDAPI, the way hhd and Handheld Companion send them. On Linux the
/// one-time setup's udev rule lets this user open it.
/// </summary>
internal static class AllyHid
{
    private const string Lib = "SDL2";
    private static readonly ushort[] Products = [0x1ABE, 0x1B4C];
    [DllImport(Lib)] private static extern int SDL_hid_init();
    [DllImport(Lib)] private static extern IntPtr SDL_hid_enumerate(ushort vendor, ushort product);
    [DllImport(Lib)] private static extern void SDL_hid_free_enumeration(IntPtr devs);
    [DllImport(Lib)] private static extern IntPtr SDL_hid_open_path(IntPtr path, int exclusive);
    [DllImport(Lib)] private static extern int SDL_hid_write(IntPtr dev, byte[] data, nuint length);
    [DllImport(Lib)] private static extern void SDL_hid_close(IntPtr dev);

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

    private static readonly object Gate = new();
    static AllyHid() => Native.NativeLibs.Ensure();

    /// <summary>A report padded to 64 bytes. Public for tests (through the callers).</summary>
    public static byte[] Report(params byte[] b) { var p = new byte[64]; b.CopyTo(p, 0); return p; }

    /// <summary>Sends the reports in order. Null when it worked, else why not (<paramref name="what"/>: "the colour").</summary>
    public static string? Write(IReadOnlyList<byte[]> reports, string what)
    {
        lock (Gate)
        {
            try
            {
                if (SDL_hid_init() != 0) return "Couldn't reach the controller";
                foreach (var product in Products)
                {
                    var list = SDL_hid_enumerate(0x0B05, product);
                    try
                    {
                        for (var p = list; p != IntPtr.Zero;)
                        {
                            var info = Marshal.PtrToStructure<HidInfo>(p);
                            if (info.UsagePage == 0xFF31 && SDL_hid_open_path(info.Path, 0) is var dev && dev != IntPtr.Zero)
                            {
                                try
                                {
                                    foreach (var r in reports)
                                    {
                                        if (SDL_hid_write(dev, r, (nuint)r.Length) < 0) return $"The controller refused {what}";
                                        Thread.Sleep(5);
                                    }
                                    return null;
                                }
                                finally { SDL_hid_close(dev); }
                            }
                            p = info.Next;
                        }
                    }
                    finally { if (list != IntPtr.Zero) SDL_hid_free_enumeration(list); }
                }
                return OperatingSystem.IsLinux() ? "Couldn't open the controller: run Vexel's one-time setup (Allow Vexel to set it)" : "Couldn't find the ROG Ally's controller";
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return "SDL is too old to talk to the controller"; }
        }
    }
}
