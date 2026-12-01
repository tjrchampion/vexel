using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>A screen mode: size in pixels and refresh rate.</summary>
public sealed record DisplayMode(int Width, int Height, int Hz)
{
    public string Size => $"{Width}×{Height}";
    /// <summary>"1920x1080" as profiles keep it.</summary>
    public string Key => $"{Width}x{Height}";
    public static (int W, int H)? ParseKey(string? key) =>
        key?.Split('x') is [var w, var h] && int.TryParse(w, out int wi) && int.TryParse(h, out int hi) ? (wi, hi) : null;
}

/// <summary>The main screen's resolution and refresh rate, for the quick menu (Command Center's own).</summary>
public interface IDisplayModes
{
    string Method { get; }
    /// <summary>Null with a reason when the modes can't be changed here.</summary>
    string? Unavailable { get; }
    DisplayMode? Current();
    IReadOnlyList<DisplayMode> Modes();
    string? Set(int width, int height, int hz);
}

public static class Display
{
    public static IDisplayModes? ForThisComputer()
    {
        if (OperatingSystem.IsWindows()) return new WindowsDisplay();
        if (OperatingSystem.IsMacOS()) return new MacDisplay();
        if (OperatingSystem.IsLinux()) return LinuxDisplay.Find();
        return null;
    }

    /// <summary>
    /// The sizes worth offering: the screen's own (largest) and smaller ones of the same shape, biggest first, at most
    /// four, always including the one in use. Public for tests.
    /// </summary>
    public static IReadOnlyList<(int W, int H)> Sizes(IReadOnlyList<DisplayMode> modes, DisplayMode? current = null)
    {
        if (modes.Count == 0) return [];
        var native = modes.OrderByDescending(m => (long)m.Width * m.Height).First();
        double shape = native.Width / (double)native.Height;
        var list = modes.Where(m => Math.Abs(m.Width / (double)m.Height - shape) < 0.02 && m.Height >= 600)
            .Select(m => (m.Width, m.Height)).Distinct().OrderByDescending(s => s.Width).Take(4).ToList();
        // The size in use is always one of them (in place of the smallest, if there are already four).
        if (current is { } c && !list.Contains((c.Width, c.Height)))
        {
            if (list.Count == 4) list.RemoveAt(3);
            list.Add((c.Width, c.Height));
            list = list.OrderByDescending(s => s.Width).ToList();
        }
        return list;
    }

    /// <summary>The refresh rates this size offers, highest first, at most four. Public for tests.</summary>
    public static IReadOnlyList<int> Rates(IReadOnlyList<DisplayMode> modes, int width, int height) =>
        modes.Where(m => m.Width == width && m.Height == height && m.Hz >= 30).Select(m => m.Hz).Distinct().OrderByDescending(h => h).Take(4).ToList();
}

/// <summary>Windows: the main screen's modes (EnumDisplaySettings), changed for now only (not saved: a restart puts it back).</summary>
internal sealed class WindowsDisplay : IDisplayModes
{
    public string Method => "Windows display settings";
    public string? Unavailable => null;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public uint IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    private const int CurrentSettings = -1;
    private const uint FieldsSizeAndRate = 0x80000 | 0x100000 | 0x400000; // width, height, frequency

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsW(string? device, int mode, ref DevMode dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsExW(string? device, ref DevMode dm, IntPtr hwnd, uint flags, IntPtr param);

    private static DevMode New() => new() { DeviceName = "", FormName = "", Size = (ushort)Marshal.SizeOf<DevMode>() };

    public DisplayMode? Current()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var dm = New();
        return EnumDisplaySettingsW(null, CurrentSettings, ref dm) ? new DisplayMode((int)dm.PelsWidth, (int)dm.PelsHeight, (int)dm.DisplayFrequency) : null;
    }

    public IReadOnlyList<DisplayMode> Modes()
    {
        var list = new List<DisplayMode>();
        if (!OperatingSystem.IsWindows()) return list;
        var dm = New();
        for (int i = 0; EnumDisplaySettingsW(null, i, ref dm) && i < 2000; i++)
            if (dm.BitsPerPel >= 24) list.Add(new DisplayMode((int)dm.PelsWidth, (int)dm.PelsHeight, (int)dm.DisplayFrequency));
        return list.Distinct().ToList();
    }

    public string? Set(int width, int height, int hz)
    {
        if (!OperatingSystem.IsWindows()) return "Windows only";
        var dm = New();
        if (!EnumDisplaySettingsW(null, CurrentSettings, ref dm)) return "Couldn't read the screen's settings";
        dm.PelsWidth = (uint)width;
        dm.PelsHeight = (uint)height;
        dm.DisplayFrequency = (uint)hz;
        dm.Fields = FieldsSizeAndRate;
        int r = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, 0, IntPtr.Zero); // 0: for now, not saved
        return r == 0 ? null : $"Windows refused {width}×{height} at {hz} Hz ({r})";
    }
}

/// <summary>Mac: the main display's modes through CoreGraphics (sizes in points, as System Settings shows them).</summary>
internal sealed class MacDisplay : IDisplayModes
{
    private const string CG = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private const string CF = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(CG)] private static extern uint CGMainDisplayID();
    [DllImport(CG)] private static extern IntPtr CGDisplayCopyAllDisplayModes(uint display, IntPtr options);
    [DllImport(CG)] private static extern IntPtr CGDisplayCopyDisplayMode(uint display);
    [DllImport(CG)] private static extern nuint CGDisplayModeGetWidth(IntPtr mode);
    [DllImport(CG)] private static extern nuint CGDisplayModeGetHeight(IntPtr mode);
    [DllImport(CG)] private static extern double CGDisplayModeGetRefreshRate(IntPtr mode);
    [DllImport(CG)] private static extern int CGDisplaySetDisplayMode(uint display, IntPtr mode, IntPtr options);
    [DllImport(CG)] private static extern void CGDisplayModeRelease(IntPtr mode);
    [DllImport(CF)] private static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(CF)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint i);
    [DllImport(CF)] private static extern void CFRelease(IntPtr cf);

    public string Method => "macOS displays";
    public string? Unavailable => null;

    private static DisplayMode Of(IntPtr m) => new((int)CGDisplayModeGetWidth(m), (int)CGDisplayModeGetHeight(m),
        CGDisplayModeGetRefreshRate(m) is var hz and > 0 ? (int)Math.Round(hz) : 60); // built-in screens say 0: their usual 60

    public DisplayMode? Current()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        var m = CGDisplayCopyDisplayMode(CGMainDisplayID());
        if (m == IntPtr.Zero) return null;
        try { return Of(m); } finally { CGDisplayModeRelease(m); }
    }

    public IReadOnlyList<DisplayMode> Modes()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        var all = CGDisplayCopyAllDisplayModes(CGMainDisplayID(), IntPtr.Zero);
        if (all == IntPtr.Zero) return [];
        try
        {
            var list = new List<DisplayMode>();
            for (nint i = 0; i < CFArrayGetCount(all); i++) list.Add(Of(CFArrayGetValueAtIndex(all, i)));
            return list.Distinct().ToList();
        }
        finally { CFRelease(all); }
    }

    public string? Set(int width, int height, int hz)
    {
        if (!OperatingSystem.IsMacOS()) return "Mac only";
        uint display = CGMainDisplayID();
        var all = CGDisplayCopyAllDisplayModes(display, IntPtr.Zero);
        if (all == IntPtr.Zero) return "Couldn't read the display's modes";
        try
        {
            for (nint i = 0; i < CFArrayGetCount(all); i++)
            {
                var m = CFArrayGetValueAtIndex(all, i);
                if (Of(m) == new DisplayMode(width, height, hz))
                    return CGDisplaySetDisplayMode(display, m, IntPtr.Zero) == 0 ? null : "macOS refused that mode";
            }
            return "This display has no such mode";
        }
        finally { CFRelease(all); }
    }
}

/// <summary>
/// Linux: xrandr in an X11 session, kscreen-doctor on KDE Plasma (Wayland too). Not in a Steam Deck's Game Mode
/// (gamescope: Steam's own menu sets the refresh rate) or GNOME on Wayland (no tool for it).
/// </summary>
internal sealed class LinuxDisplay : IDisplayModes
{
    private readonly bool _kde;
    private readonly string? _unavailable;
    private string? _output;

    private LinuxDisplay(bool kde, string? unavailable) { _kde = kde; _unavailable = unavailable; }

    public string Method => _kde ? "kscreen-doctor" : "xrandr";
    public string? Unavailable => _unavailable;

    public static LinuxDisplay? Find()
    {
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("gamescope", StringComparison.OrdinalIgnoreCase) == true)
            return new LinuxDisplay(false, "In Game Mode, Steam's own menu (•••) sets the refresh rate.");
        if (HostShell.Run("kscreen-doctor", ["-o"], 4000) is { Code: 0 }) return new LinuxDisplay(true, null);
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null && HostShell.Run("xrandr", ["--current"], 4000) is { Code: 0 }) return new LinuxDisplay(false, null);
        return null;
    }

    public DisplayMode? Current() => Parse().FirstOrDefault(m => m.Current).Mode;
    public IReadOnlyList<DisplayMode> Modes() => Parse().Select(m => m.Mode).Distinct().ToList();

    public string? Set(int width, int height, int hz)
    {
        if (_unavailable is not null) return _unavailable;
        if (_output is null) Parse();
        if (_output is null) return "Couldn't find the screen";
        var r = _kde
            ? HostShell.Run("kscreen-doctor", [$"output.{_output}.mode.{width}x{height}@{hz}"], 8000)
            : HostShell.Run("xrandr", ["--output", _output, "--mode", $"{width}x{height}", "--rate", hz.ToString()], 8000);
        return r is { Code: 0 } ? null : $"Couldn't set {width}×{height} at {hz} Hz: {r?.Output.Trim()}";
    }

    private List<(DisplayMode Mode, bool Current)> Parse()
    {
        var list = new List<(DisplayMode, bool)>();
        if (_unavailable is not null) return list;
        if (_kde)
        {
            var r = HostShell.Run("kscreen-doctor", ["-o"], 4000);
            if (r is not { Code: 0 } k) return list;
            var text = System.Text.RegularExpressions.Regex.Replace(k.Output, @"\x1B\[[0-9;]*m", "");
            return ParseKscreen(text, out _output);
        }
        var x = HostShell.Run("xrandr", ["--current"], 4000);
        return x is { Code: 0 } ok ? ParseXrandr(ok.Output, out _output) : list;
    }

    /// <summary>xrandr's list for the main connected output: "   1920x1080     60.00*+  50.00". Public for tests.</summary>
    public static List<(DisplayMode Mode, bool Current)> ParseXrandr(string text, out string? output)
    {
        output = null;
        var list = new List<(DisplayMode, bool)>();
        bool inOutput = false;
        foreach (var line in text.Split('\n'))
        {
            if (!line.StartsWith(' '))
            {
                if (output is not null && list.Count > 0) break; // only the first connected (primary first if marked)
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                inOutput = parts.Length > 1 && parts[1] == "connected";
                if (inOutput) output = parts[0];
                continue;
            }
            if (!inOutput) continue;
            var cols = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 2 || DisplayMode.ParseKey(cols[0]) is not { } size) continue;
            foreach (var c in cols.Skip(1))
                if (double.TryParse(c.TrimEnd('*', '+'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double hz))
                    list.Add((new DisplayMode(size.W, size.H, (int)Math.Round(hz)), c.Contains('*')));
        }
        return list;
    }

    /// <summary>kscreen-doctor -o: "Output: 1 eDP-1 ... Modes: 1:1920x1200@60*! 2:1920x1200@120 ...". Public for tests.</summary>
    public static List<(DisplayMode Mode, bool Current)> ParseKscreen(string text, out string? output)
    {
        output = null;
        var list = new List<(DisplayMode, bool)>();
        foreach (var block in text.Split("Output:", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!block.Contains("enabled") || block.Contains("disabled")) continue;
            var head = block.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 2) continue;
            output = head[1];
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(block, @"\d+:(\d+)x(\d+)@([0-9.]+)([*!]*)"))
                list.Add((new DisplayMode(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                    (int)Math.Round(double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture))), m.Groups[4].Value.Contains('*')));
            if (list.Count > 0) break;
        }
        return list;
    }
}
