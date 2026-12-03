using System.Globalization;
using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>How the computer's doing now. Null: not known here.</summary>
public sealed record PerfSample(int? Fps = null, int? Gpu = null, int? GpuTemp = null, double? GpuWatts = null, int? Cpu = null, int? CpuTemp = null,
    double? BatteryWatts = null, int? Battery = null);

/// <summary>
/// Frame rate, load, temperatures and power, for the display over games. Nothing goes into the game: AMD's and NVIDIA's own
/// driver libraries, Windows' counters, and Linux's sensor files. The frame rate: AMD's driver; on other Windows graphics,
/// Windows' own frame events, which need permission once (<see cref="FrameCounter"/>); on Linux, not (MangoHud shows it).
/// </summary>
public sealed class PerfStats : IDisposable
{
    private readonly AmdGraphics? _amd;
    private readonly Nvml? _nv;
    private (ulong Idle, ulong All) _cpu;

    public PerfStats(AmdGraphics? amd = null)
    {
        _amd = amd;
        if (amd is null && !OperatingSystem.IsMacOS()) _nv = Nvml.Open();
    }

    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
    /// <summary>The frame rate needs Windows' frame events here, so permission.</summary>
    public bool NeedsFrameEvents => OperatingSystem.IsWindows() && _amd is null;

    /// <summary>Now. Off the UI thread: some of it takes a few milliseconds.</summary>
    public PerfSample Read(int? fps = null)
    {
        var s = new PerfSample(fps, Cpu: CpuUsage(), Battery: SystemPower.Battery()?.Percent);
        if (_amd?.Metrics() is { } a) s = s with { Fps = a.Fps ?? fps, Gpu = a.Usage, GpuTemp = a.Temp, GpuWatts = a.Watts };
        else if (_nv?.Read() is { } n) s = s with { Gpu = n.Usage, GpuTemp = n.Temp, GpuWatts = n.Watts };
        if (OperatingSystem.IsWindows()) s = s with { BatteryWatts = WindowsDischarge() };
        if (OperatingSystem.IsLinux()) s = LinuxRead(s, "/sys", File.Exists);
        return s;
    }

    // ---- Processor ----

    private int? CpuUsage()
    {
        (ulong Idle, ulong All)? now = null;
        if (OperatingSystem.IsWindows()) { if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) now = (idle, kernel + user); }
        else if (OperatingSystem.IsLinux()) now = ParseStat(HostShell.Read("/proc/stat"));
        if (now is not { } n) return null;
        var was = _cpu;
        _cpu = n;
        return was.All == 0 || n.All <= was.All ? null : (int)Math.Round(100 * (1 - (double)(n.Idle - was.Idle) / (n.All - was.All)));
    }

    /// <summary>/proc/stat's first line: idle and all. Public for tests.</summary>
    public static (ulong Idle, ulong All)? ParseStat(string? text)
    {
        var f = text?.Split('\n')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f is not { Length: > 5 } || f[0] != "cpu") return null;
        var v = f.Skip(1).Take(8).Select(x => ulong.TryParse(x, out var u) ? u : 0).ToArray();
        return (v[3] + v[4], v.Aggregate(0UL, (a, b) => a + b));
    }

    // ---- Linux: /sys ----

    /// <summary>Sensors under <paramref name="root"/> ("/sys"). Public for tests.</summary>
    public static PerfSample LinuxRead(PerfSample s, string root, Func<string, bool> exists)
    {
        foreach (var hw in HostShell.Glob(root + "/class/hwmon/*"))
        {
            string? name = HostShell.Read(hw + "/name");
            switch (name)
            {
                case "amdgpu" or "i915" or "xe":
                    s = s with { GpuTemp = Milli(hw + "/temp1_input") ?? s.GpuTemp, GpuWatts = Micro(hw + "/power1_average") ?? Micro(hw + "/power1_input") ?? s.GpuWatts };
                    break;
                case "k10temp" or "coretemp" or "zenpower" or "cpu_thermal":
                    s = s with { CpuTemp = Milli(hw + "/temp1_input") ?? s.CpuTemp };
                    break;
            }
        }
        foreach (var busy in HostShell.Glob(root + "/class/drm/card*/device/gpu_busy_percent"))
            if (int.TryParse(HostShell.Read(busy), out int g)) { s = s with { Gpu = g }; break; }
        foreach (var bat in HostShell.Glob(root + "/class/power_supply/BAT*"))
        {
            if (HostShell.Read(bat + "/status") != "Discharging") continue;
            double? w = Micro(bat + "/power_now");
            if (w is null && Micro(bat + "/current_now") is { } a && Micro(bat + "/voltage_now") is { } v) w = a * v;
            s = s with { BatteryWatts = w };
        }
        return s;

        static double? Micro(string f) => double.TryParse(HostShell.Read(f), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0 ? v / 1_000_000 : null;
        static int? Milli(string f) => double.TryParse(HostShell.Read(f), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? (int)Math.Round(v / 1000) : null;
    }

    // ---- Windows ----

    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryState
    {
        public byte AcOnLine, BatteryPresent, Charging, Discharging, S1, S2, S3, Tag;
        public uint MaxCapacity, RemainingCapacity;
        public int Rate;
        public uint EstimatedTime, Alert1, Alert2;
    }

    private static double? WindowsDischarge()
    {
        try { return CallNtPowerInformation(5, IntPtr.Zero, 0, out BatteryState b, Marshal.SizeOf<BatteryState>()) == 0 && b.BatteryPresent != 0 && b.Discharging != 0 && b.Rate < 0 && b.Rate > -300_000 ? -b.Rate / 1000.0 : null; }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [DllImport("powrprof.dll")] private static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize, out BatteryState output, int outputSize);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    /// <summary>"60 fps  ·  GPU 92% 71°  ·  18 W": the line over the game. Public for tests.</summary>
    public static IReadOnlyList<(string Name, string Value)> Lines(PerfSample s, bool full)
    {
        var list = new List<(string, string)>();
        string Deg(int? t) => t is { } v ? $" {v}°" : "";
        if (s.Fps is { } fps) list.Add(("FPS", fps.ToString(CultureInfo.InvariantCulture)));
        if (!full)
        {
            if (s.BatteryWatts is { } bw) list.Add(("Battery", W(bw)));
            else if (s.GpuTemp is { } gt) list.Add(("GPU", $"{gt}°"));
            return list;
        }
        if (s.Gpu is { } g) list.Add(("GPU", $"{g}%{Deg(s.GpuTemp)}"));
        else if (s.GpuTemp is { } t) list.Add(("GPU", $"{t}°"));
        if (s.GpuWatts is { } w and > 0) list.Add(("GPU power", W(w)));
        if (s.Cpu is { } c) list.Add(("CPU", $"{c}%{Deg(s.CpuTemp)}"));
        if (s.BatteryWatts is { } b) list.Add(("Battery", $"{W(b)}{(s.Battery is { } p ? $" · {p}%" : "")}"));
        else if (s.Battery is { } p2) list.Add(("Battery", $"{p2}%"));
        return list;
        static string W(double v) => v.ToString(v < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " W";
    }

    public void Dispose() => _nv?.Dispose();
}

/// <summary>NVIDIA's management library, which its driver installs.</summary>
internal sealed unsafe class Nvml : IDisposable
{
    private readonly IntPtr _lib, _device;
    private Nvml(IntPtr lib, IntPtr device) { _lib = lib; _device = device; }

    public static Nvml? Open()
    {
        IntPtr lib = 0;
        foreach (var n in OperatingSystem.IsWindows() ? new[] { "nvml.dll" } : ["libnvidia-ml.so.1"])
            if (NativeLibrary.TryLoad(n, out lib)) break;
        if (lib == 0) return null;
        try
        {
            IntPtr dev;
            if (NativeLibrary.TryGetExport(lib, "nvmlInit_v2", out var init) && ((delegate* unmanaged[Cdecl]<int>)init)() == 0
                && NativeLibrary.TryGetExport(lib, "nvmlDeviceGetHandleByIndex_v2", out var get) && ((delegate* unmanaged[Cdecl]<uint, IntPtr*, int>)get)(0, &dev) == 0)
                return new Nvml(lib, dev);
        }
        catch { }
        NativeLibrary.Free(lib);
        return null;
    }

    public (int? Usage, int? Temp, double? Watts) Read()
    {
        uint v;
        uint* util = stackalloc uint[2];
        int? usage = NativeLibrary.TryGetExport(_lib, "nvmlDeviceGetUtilizationRates", out var f) && ((delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)f)(_device, util) == 0 ? (int)util[0] : null;
        int? temp = NativeLibrary.TryGetExport(_lib, "nvmlDeviceGetTemperature", out f) && ((delegate* unmanaged[Cdecl]<IntPtr, int, uint*, int>)f)(_device, 0, &v) == 0 ? (int)v : null;
        double? watts = NativeLibrary.TryGetExport(_lib, "nvmlDeviceGetPowerUsage", out f) && ((delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)f)(_device, &v) == 0 ? v / 1000.0 : null;
        return (usage, temp, watts);
    }

    public void Dispose()
    {
        if (NativeLibrary.TryGetExport(_lib, "nvmlShutdown", out var f)) ((delegate* unmanaged[Cdecl]<int>)f)();
    }
}
