using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// The performance mode (Quiet, Balanced, Performance): the maker's own modes on a handheld, which set the fans and the
/// power limits together (ASUS's Silent / Performance / Turbo, Lenovo's Quiet / Balanced / Performance), the kernel's
/// platform profile or power-profiles-daemon on Linux, and Windows' power mode everywhere else (any PC or laptop).
/// And on handhelds that allow it, the fan at full speed.
/// </summary>
public interface IPerformance
{
    /// <summary>How it's set, for the logs: "ASUS firmware", "Windows power mode"…</summary>
    string Method { get; }
    ControlState State { get; }
    string? Hint { get; }
    /// <summary>
    /// The maker's modes set their own power limits, so picking one replaces the power limit slider's value, and moving
    /// the slider leaves the mode (Lenovo: its "custom" mode).
    /// </summary>
    bool ModeReplacesLimit { get; }
    /// <summary>The mode now, when it can be read (0 Quiet, 1 Balanced, 2 Performance).</summary>
    int? Current { get; }
    /// <summary>Are there modes to pick (false: only the fan)?</summary>
    bool HasModes { get; }
    Task<string?> SetModeAsync(int mode);
    /// <summary>Can the fan be put at full speed here?</summary>
    bool CanMaxFan { get; }
    /// <summary>Full speed, or back to the firmware's own control.</summary>
    Task<string?> SetFanAsync(bool max);
    Task<string?> SetUpAsync();
}

public static class Performance
{
    public static readonly IReadOnlyList<string> ModeNames = ["Quiet", "Balanced", "Performance"];
    public const int Quiet = 0, Balanced = 1, Fast = 2;

    /// <summary>What this computer offers (null: nothing, e.g. a Mac).</summary>
    public static IPerformance? For(HandheldDevice? device)
    {
        if (OperatingSystem.IsMacOS())
            return device is not null && Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 } ? new PretendPerformance() : null;
        if (OperatingSystem.IsWindows())
        {
            if (device?.Maker == HandheldMaker.Asus) return new AsusPerformance();
            if (device?.Maker == HandheldMaker.Lenovo) return new LenovoPerformance();
            return new WindowsPowerMode(); // any PC, laptop or other handheld
        }
        if (OperatingSystem.IsLinux()) return LinuxPerformance.Find(device);
        return null;
    }
}

internal sealed class PretendPerformance : IPerformance
{
    public bool HasModes => true;
    public string Method => "pretend";
    public ControlState State => ControlState.Ready;
    public string? Hint => null;
    public bool ModeReplacesLimit => false;
    public int? Current { get; private set; } = Performance.Balanced;
    public Task<string?> SetModeAsync(int mode) { Current = mode; return Task.FromResult<string?>(null); }
    public bool CanMaxFan => true;
    public Task<string?> SetFanAsync(bool max) => Task.FromResult<string?>(null);
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);
}

/// <summary>
/// ROG Ally family on Windows, through ASUS's ACPI driver like the power limits (the way G-Helper does it): the
/// firmware's thermal policy (Silent / Performance / Turbo, which sets the fan curve and power limits together), and the
/// fan at full speed by giving both fans a flat 100% curve. Picking a mode again puts the firmware's curve back.
/// </summary>
internal sealed class AsusPerformance : IPerformance
{
    public bool HasModes => true;
    internal const uint ThermalPolicy = 0x00120075, CpuFanCurve = 0x00110024, GpuFanCurve = 0x00110025;
    /// <summary>The firmware's values for Quiet, Balanced, Performance: Silent 2, Performance 0, Turbo 1.</summary>
    internal static readonly uint[] PolicyFor = [2, 0, 1];
    private int _mode = Performance.Balanced;

    public string Method => "ASUS firmware";
    public ControlState State => ControlState.Ready;
    public string? Hint => "Quiet, Balanced and Performance are ASUS's Silent, Performance and Turbo. Armoury Crate can change it back.";
    public bool ModeReplacesLimit => false; // Vexel sets its power limit again after the mode (as G-Helper does)
    public int? Current => Asus.Get(ThermalPolicy) is { } v ? Array.IndexOf(PolicyFor, v) is var i and >= 0 ? i : null : null;
    public bool CanMaxFan => true;
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);

    public Task<string?> SetModeAsync(int mode)
    {
        _mode = Math.Clamp(mode, 0, 2);
        return Task.Run(() => Asus.Set(ThermalPolicy, PolicyFor[_mode]));
    }

    public Task<string?> SetFanAsync(bool max) => Task.Run(() =>
    {
        if (!max) return Asus.Set(ThermalPolicy, PolicyFor[_mode]); // the mode's own curve again
        var curve = FlatCurve(100);
        return Asus.SetBytes(CpuFanCurve, curve) ?? Asus.SetBytes(GpuFanCurve, curve);
    });

    /// <summary>A fan curve: eight temperatures (°C) then the fan's percentage at each.</summary>
    internal static byte[] FlatCurve(byte percent) => [30, 40, 50, 60, 70, 80, 90, 100, .. Enumerable.Repeat(percent, 8)];
}

/// <summary>ASUS's ACPI driver (\\.\ATKACPI): set (DEVS) and read (DSTS) a firmware device.</summary>
internal static class Asus
{
    private const uint Devs = 0x53564544, Dsts = 0x53545344, ControlCode = 0x0022240C;

    public static string? Set(uint device, uint value) => Call(Devs, [.. BitConverter.GetBytes(device), .. BitConverter.GetBytes(value)], out _);
    public static string? SetBytes(uint device, byte[] value) => Call(Devs, [.. BitConverter.GetBytes(device), .. value], out _);

    /// <summary>A device's value, or null (the firmware marks a present device with 0x10000).</summary>
    public static uint? Get(uint device)
    {
        if (Call(Dsts, BitConverter.GetBytes(device), out var r) is not null || r < 0x10000) return null;
        return r - 0x10000;
    }

    /// <summary>The driver's buffer: method id, argument length, then the arguments.</summary>
    internal static byte[] Buffer(uint method, byte[] args) => [.. BitConverter.GetBytes(method), .. BitConverter.GetBytes((uint)args.Length), .. args];

    private static string? Call(uint method, byte[] args, out uint result)
    {
        result = 0;
        if (!OperatingSystem.IsWindows()) return "Windows only";
        using var h = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (h.IsInvalid) return "ASUS's ACPI driver isn't there (is the ASUS System Control Interface installed?)";
        var input = Buffer(method, args);
        var output = new byte[16];
        if (!DeviceIoControl(h, ControlCode, input, (uint)input.Length, output, (uint)output.Length, out _, IntPtr.Zero))
            return $"ASUS firmware refused it (error {Marshal.GetLastWin32Error()})";
        result = BitConverter.ToUInt32(output, 0);
        return null;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, byte[] input, uint inputSize, byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
}

/// <summary>
/// Legion Go family on Windows: Lenovo's own modes (Quiet, Balanced, Performance; the power limit slider uses its
/// custom mode) and the fan at full speed, through Lenovo's WMI, sent to Vexel's admin helper.
/// </summary>
internal sealed class LenovoPerformance : IPerformance
{
    public bool HasModes => true;
    public string Method => "Lenovo firmware";
    public ControlState State => ElevatedHelper.Running ? ControlState.Ready : ControlState.NeedsSetup;
    public string? Hint => ElevatedHelper.Running ? "Picking a mode uses Lenovo's own power limits; moving the power limit switches to its custom mode."
        : "Windows asks for permission once each time Vexel starts.";
    public bool ModeReplacesLimit => true;
    public int? Current { get; private set; }
    public bool CanMaxFan => true;
    public Task<string?> SetUpAsync() => ElevatedHelper.StartAsync();

    public async Task<string?> SetModeAsync(int mode)
    {
        if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } e) return e;
        mode = Math.Clamp(mode, 0, 2);
        var err = await ElevatedHelper.SendAsync($"lenovo-mode {mode + 1}"); // Lenovo: 1 quiet, 2 balanced, 3 performance
        if (err is null) Current = mode;
        return err;
    }

    public async Task<string?> SetFanAsync(bool max)
    {
        if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } e) return e;
        return await ElevatedHelper.SendAsync($"lenovo-fan {(max ? 1 : 0)}");
    }
}

/// <summary>
/// Windows' own power mode (Best power efficiency / Balanced / Best performance): any PC or laptop, and handhelds whose
/// maker's modes Vexel doesn't know (MSI Claw, AyaNeo…). No admin rights. The fans follow Windows' own choice.
/// </summary>
internal sealed class WindowsPowerMode : IPerformance
{
    public bool HasModes => true;
    private static readonly Guid[] Modes =
    [
        new("961cc777-2547-4f9d-8174-7d86181b8a7a"), // best power efficiency
        Guid.Empty,                                  // balanced
        new("ded574b5-45a0-4f42-8737-46345c09c238"), // best performance
    ];

    public string Method => "Windows power mode";
    public ControlState State => ControlState.Ready;
    public string? Hint => "Windows' power mode. The fans follow it.";
    public bool ModeReplacesLimit => false;
    public bool CanMaxFan => false;
    public Task<string?> SetFanAsync(bool max) => Task.FromResult<string?>("This computer's fan can't be set from Vexel");
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);

    public int? Current
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            try { return PowerGetEffectiveOverlayScheme(out var g) == 0 ? Array.IndexOf(Modes, g) is var i and >= 0 ? i : null : null; }
            catch (EntryPointNotFoundException) { return null; }
        }
    }

    public Task<string?> SetModeAsync(int mode) => Task.FromResult(Set(Modes[Math.Clamp(mode, 0, 2)]));

    /// <summary>Also used by the gaming boost (best performance).</summary>
    public static string? Set(Guid mode)
    {
        if (!OperatingSystem.IsWindows()) return "Windows only";
        try
        {
            uint r = PowerSetActiveOverlayScheme(mode);
            return r == 0 ? null : $"Windows refused the power mode (error {r})";
        }
        catch (EntryPointNotFoundException) { return "This version of Windows has no power modes"; }
    }

    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerGetEffectiveOverlayScheme(out Guid scheme);
}

/// <summary>
/// Linux: power-profiles-daemon when it's running (no password; GNOME, KDE and SteamOS's own power menu use it),
/// otherwise the kernel's platform profile (the maker's modes: asus-wmi, lenovo-wmi), which the one-time setup lets
/// this user write. The fan at full speed: ASUS's fan control (pwm1_enable 0 = full, 2 = automatic).
/// </summary>
internal sealed class LinuxPerformance : IPerformance
{
    internal const string Profile = "/sys/firmware/acpi/platform_profile";
    private readonly bool _daemon;
    private readonly string? _fan;
    private readonly IReadOnlyList<string> _choices;
    private readonly bool _lenovo;

    private LinuxPerformance(bool daemon, IReadOnlyList<string> choices, string? fan, bool lenovo)
    {
        _daemon = daemon;
        _choices = choices;
        _fan = fan;
        _lenovo = lenovo;
    }

    public string Method => _daemon ? "power-profiles-daemon" : "platform profile";
    private bool? _writable;
    private bool Writable => _writable ??= (_daemon || HostShell.CanWrite(Profile)) && (_fan is null || HostShell.CanWrite(_fan));
    public ControlState State => Writable ? ControlState.Ready : ControlState.NeedsSetup;
    public string? Hint => State == ControlState.Ready ? null : "Setting it needs root once: Vexel asks for your password.";
    public bool ModeReplacesLimit => _lenovo && !_daemon;
    public bool CanMaxFan => _fan is not null;
    public bool HasModes => _daemon || _choices.Count > 0;

    public int? Current
    {
        get
        {
            string? now = _daemon ? HostShell.Run("powerprofilesctl", ["get"], 3000)?.Output.Trim() : HostShell.Read(Profile);
            return now switch
            {
                "power-saver" or "low-power" or "quiet" or "cool" => Performance.Quiet,
                "balanced" => Performance.Balanced,
                "performance" or "balanced-performance" => Performance.Fast,
                _ => null,
            };
        }
    }

    /// <summary>The kernel's name for a mode, from what this machine offers.</summary>
    internal static string? KernelName(int mode, IReadOnlyList<string> choices)
    {
        string[] want = mode switch
        {
            Performance.Quiet => ["quiet", "low-power", "cool"],
            Performance.Fast => ["performance", "balanced-performance"],
            _ => ["balanced"],
        };
        return want.FirstOrDefault(choices.Contains);
    }

    public Task<string?> SetModeAsync(int mode) => Task.Run(() =>
    {
        mode = Math.Clamp(mode, 0, 2);
        if (_daemon)
        {
            string name = mode switch { Performance.Quiet => "power-saver", Performance.Fast => "performance", _ => "balanced" };
            var r = HostShell.Run("powerprofilesctl", ["set", name], 5000);
            return r is { Code: 0 } ? null : "power-profiles-daemon refused: " + (r?.Output.Trim() ?? "couldn't start powerprofilesctl");
        }
        if (KernelName(mode, _choices) is not { } k) return "This machine has no such mode";
        var err = HostShell.Write(Profile, k);
        if (err is not null) _writable = null;
        return err;
    });

    public Task<string?> SetFanAsync(bool max) => Task.Run(() =>
    {
        if (_fan is null) return "This handheld's fan can't be set from Vexel";
        var err = HostShell.Write(_fan, max ? "0" : "2");
        if (err is not null) _writable = null;
        return err;
    });

    public async Task<string?> SetUpAsync()
    {
        var e = await LinuxPowerSetup.RunAsync();
        _writable = null;
        return e;
    }

    public static LinuxPerformance? Find(HandheldDevice? d)
    {
        bool daemon = HostShell.Run("powerprofilesctl", ["get"], 3000) is { Code: 0 };
        var choices = (HostShell.Read(Profile + "_choices") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? fan = null;
        foreach (var name in HostShell.Glob("/sys/class/hwmon/hwmon*/name"))
            if (HostShell.Read(name) is "asus" or "asus_nb_wmi" && Path.Combine(Path.GetDirectoryName(name)!, "pwm1_enable") is var f && File.Exists(f))
            { fan = f; break; }
        if (!daemon && choices.Length == 0) return fan is null ? null : new LinuxPerformance(false, [], fan, false);
        return new LinuxPerformance(daemon, choices, fan, d?.Maker == HandheldMaker.Lenovo);
    }
}
