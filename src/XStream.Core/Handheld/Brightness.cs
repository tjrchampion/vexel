using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>The built-in screen's brightness, 0–100.</summary>
public interface IBrightness
{
    string Method { get; }
    /// <summary>Now, or null if it can't be read.</summary>
    int? Get();
    /// <summary>Null when it worked, else why not.</summary>
    string? Set(int percent);
}

/// <summary>
/// The built-in screen's brightness: Windows through WMI (any laptop or handheld; no admin rights), Linux through the
/// backlight (written directly once the power setup allowed it, else through logind, which lets the signed-in user
/// set it), a Mac through DisplayServices (Apple's own, unpublished, for the built-in display).
/// </summary>
public static class Brightness
{
    public static IBrightness? ForThisComputer()
    {
        try
        {
            if (OperatingSystem.IsMacOS()) return MacBrightness.Create();
            if (OperatingSystem.IsWindows()) return WindowsBrightness.Create();
            if (OperatingSystem.IsLinux()) return LinuxBrightness.Create();
        }
        catch { }
        return null;
    }
}

internal sealed class MacBrightness : IBrightness
{
    private const string DisplayServices = "/System/Library/PrivateFrameworks/DisplayServices.framework/DisplayServices";
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    [DllImport(DisplayServices)] private static extern int DisplayServicesGetBrightness(uint display, out float brightness);
    [DllImport(DisplayServices)] private static extern int DisplayServicesSetBrightness(uint display, float brightness);
    [DllImport(CoreGraphics)] private static extern uint CGMainDisplayID();
    [DllImport(CoreGraphics)] private static extern int CGGetOnlineDisplayList(uint max, uint[] displays, out uint count);
    [DllImport(CoreGraphics)] private static extern int CGDisplayIsBuiltin(uint display);

    private readonly uint _display;
    private MacBrightness(uint display) => _display = display;
    public string Method => "macOS";

    public static MacBrightness? Create()
    {
        var list = new uint[16];
        if (CGGetOnlineDisplayList(16, list, out uint n) != 0) return null;
        foreach (var d in list.Take((int)n))
            if (CGDisplayIsBuiltin(d) != 0 && DisplayServicesGetBrightness(d, out _) == 0) return new MacBrightness(d);
        return null; // a Mac mini, or the lid's shut: no built-in screen to dim
    }

    public int? Get() => DisplayServicesGetBrightness(_display, out float b) == 0 ? (int)Math.Round(b * 100) : null;
    public string? Set(int percent) =>
        DisplayServicesSetBrightness(_display, Math.Clamp(percent, 1, 100) / 100f) == 0 ? null : "macOS refused the brightness";
}

internal sealed class WindowsBrightness : IBrightness
{
    public string Method => "Windows (WMI)";

    public static WindowsBrightness? Create() => Query() is null ? null : new WindowsBrightness();

    private static int? Query()
    {
        var r = HostShell.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
            "(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness -ErrorAction Stop | Select-Object -First 1).CurrentBrightness"], 8000);
        return r is { Code: 0 } x && int.TryParse(x.Output.Trim(), out int v) ? v : null;
    }

    public int? Get() => Query();

    public string? Set(int percent)
    {
        var r = HostShell.Run("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command",
            $"Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods -ErrorAction Stop | Select-Object -First 1 | Invoke-CimMethod -MethodName WmiSetBrightness -Arguments @{{Timeout=1; Brightness={Math.Clamp(percent, 0, 100)}}} | Out-Null"], 8000);
        return r is { Code: 0 } ? null : "Windows refused the brightness: " + r?.Output;
    }
}

internal sealed class LinuxBrightness(string dir, int max) : IBrightness
{
    private readonly string _name = Path.GetFileName(dir);
    public string Method => "backlight " + Path.GetFileName(dir);

    /// <summary>The panel's own backlight first (amdgpu_bl*, intel_backlight), the firmware's generic one last.</summary>
    public static LinuxBrightness? Create()
    {
        var dirs = HostShell.Glob("/sys/class/backlight/*").ToList();
        foreach (var d in dirs.OrderBy(d => Path.GetFileName(d).StartsWith("acpi_video", StringComparison.Ordinal) ? 1 : 0))
            if (int.TryParse(HostShell.Read(Path.Combine(d, "max_brightness")), out int m) && m > 0) return new LinuxBrightness(d, m);
        return null;
    }

    public int? Get() => int.TryParse(HostShell.Read(Path.Combine(dir, "brightness")), out int v) ? (int)Math.Round(v * 100.0 / max) : null;

    public string? Set(int percent)
    {
        // Never fully dark: 1% at least.
        int raw = Math.Max(1, (int)Math.Round(Math.Clamp(percent, 1, 100) * max / 100.0));
        string file = Path.Combine(dir, "brightness");
        if (HostShell.CanWrite(file) && HostShell.Write(file, raw.ToString()) is null) return null;
        var r = HostShell.Run("busctl", ["call", "org.freedesktop.login1", "/org/freedesktop/login1/session/auto",
            "org.freedesktop.login1.Session", "SetBrightness", "ssu", "backlight", _name, raw.ToString()], 5000);
        return r is { Code: 0 } ? null : "Couldn't set the brightness: " + (r?.Output ?? "busctl isn't installed");
    }
}
