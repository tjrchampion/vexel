using System.Runtime.InteropServices;

namespace XStream.Core.Input;

/// <summary>How a controller is connected.</summary>
public enum PadLink { Unknown, Usb, Bluetooth }

/// <summary>
/// Works out a controller's connection from its HID device path (SDL's <c>SDL_GameControllerPath</c>), asking the
/// system where the path alone doesn't say:
/// <list type="bullet">
/// <item>Windows: Bluetooth HID paths name the Bluetooth HID service ({00001124-…}, or {00001812-…} for Bluetooth LE); USB ones start <c>HID#VID_</c>.</item>
/// <item>Linux: <c>/dev/hidrawN</c>; its <c>HID_ID</c> in sysfs starts with the bus (0003 USB, 0005 Bluetooth).</item>
/// <item>macOS: <c>DevSrvsID:&lt;id&gt;</c>, an IOKit registry entry whose <c>Transport</c> property is "USB" or "Bluetooth".</item>
/// </list>
/// Unknown when it can't tell (an older SDL, a non-HID driver); callers then fall back to guessing.
/// </summary>
public static class PadLinkDetect
{
    public static PadLink FromPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return PadLink.Unknown;
        try
        {
            if (FromWindowsPath(path) is var w and not PadLink.Unknown) return w;
            if (path.StartsWith("/dev/hidraw", StringComparison.Ordinal))
            {
                var uevent = $"/sys/class/hidraw/{Path.GetFileName(path)}/device/uevent";
                return File.Exists(uevent) ? FromLinuxUevent(File.ReadAllText(uevent)) : PadLink.Unknown;
            }
            if (OperatingSystem.IsMacOS() && MacRegistryId(path) is { } id) return FromTransport(MacTransport(id));
        }
        catch (Exception) { } // never let a lookup break the controller
        return PadLink.Unknown;
    }

    /// <summary>A Windows HID device interface path. Public for tests.</summary>
    public static PadLink FromWindowsPath(string path)
    {
        if (path.Contains("{00001124-0000-1000-8000-00805f9b34fb}", StringComparison.OrdinalIgnoreCase)
            || path.Contains("{00001812-0000-1000-8000-00805f9b34fb}", StringComparison.OrdinalIgnoreCase)
            || path.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) || path.Contains("BTHLEDEVICE", StringComparison.OrdinalIgnoreCase))
            return PadLink.Bluetooth;
        if (path.Contains("HID#VID_", StringComparison.OrdinalIgnoreCase) || path.Contains("USB#VID_", StringComparison.OrdinalIgnoreCase))
            return PadLink.Usb;
        return PadLink.Unknown;
    }

    /// <summary>A Linux hidraw device's uevent ("HID_ID=0005:0000054C:00000CE6"). Public for tests.</summary>
    public static PadLink FromLinuxUevent(string uevent)
    {
        foreach (var line in uevent.Split('\n'))
        {
            if (!line.StartsWith("HID_ID=", StringComparison.Ordinal)) continue;
            var bus = line[7..].Split(':')[0];
            return bus.TrimStart('0') switch { "3" => PadLink.Usb, "5" => PadLink.Bluetooth, _ => PadLink.Unknown };
        }
        return PadLink.Unknown;
    }

    /// <summary>An IOKit Transport property ("USB", "Bluetooth", "Bluetooth Low Energy"). Public for tests.</summary>
    public static PadLink FromTransport(string? transport) =>
        transport is null ? PadLink.Unknown
        : transport.StartsWith("Bluetooth", StringComparison.OrdinalIgnoreCase) ? PadLink.Bluetooth
        : transport.Equals("USB", StringComparison.OrdinalIgnoreCase) ? PadLink.Usb
        : PadLink.Unknown;

    /// <summary>The registry entry id in a macOS HID path ("DevSrvsID:4294970384"). Public for tests.</summary>
    public static ulong? MacRegistryId(string path) =>
        path.StartsWith("DevSrvsID:", StringComparison.Ordinal) && ulong.TryParse(path.AsSpan(10), out var id) ? id : null;

    private const string IOKit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(IOKit)] private static extern IntPtr IORegistryEntryIDMatching(ulong entryId);
    [DllImport(IOKit)] private static extern uint IOServiceGetMatchingService(uint mainPort, IntPtr matching); // consumes matching
    [DllImport(IOKit)] private static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);
    [DllImport(IOKit)] private static extern int IOObjectRelease(uint obj);
    [DllImport(CF)] private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string s, uint encoding);
    [DllImport(CF)] private static extern bool CFStringGetCString(IntPtr s, byte[] buffer, long size, uint encoding);
    [DllImport(CF)] private static extern IntPtr CFGetTypeID(IntPtr cf);
    [DllImport(CF)] private static extern IntPtr CFStringGetTypeID();
    [DllImport(CF)] private static extern void CFRelease(IntPtr cf);
    private const uint Utf8 = 0x08000100;

    private static string? MacTransport(ulong id)
    {
        var matching = IORegistryEntryIDMatching(id);
        if (matching == IntPtr.Zero) return null;
        uint service = IOServiceGetMatchingService(0, matching);
        if (service == 0) return null;
        var key = CFStringCreateWithCString(IntPtr.Zero, "Transport", Utf8);
        try
        {
            var value = IORegistryEntryCreateCFProperty(service, key, IntPtr.Zero, 0);
            if (value == IntPtr.Zero) return null;
            try
            {
                if (CFGetTypeID(value) != CFStringGetTypeID()) return null;
                var buf = new byte[64];
                return CFStringGetCString(value, buf, buf.Length, Utf8) ? System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0') : null;
            }
            finally { CFRelease(value); }
        }
        finally { CFRelease(key); IOObjectRelease(service); }
    }
}
