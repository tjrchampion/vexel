using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>Whether a control can be used now.</summary>
public enum ControlState
{
    /// <summary>Works.</summary>
    Ready,
    /// <summary>Works after a one-time setup that asks for the computer's password (<see cref="IPowerLimit.SetUpAsync"/>).</summary>
    NeedsSetup,
    /// <summary>Can't on this computer; <see cref="IPowerLimit.Hint"/> says why.</summary>
    Unavailable,
}

/// <summary>
/// A handheld's power limit (TDP), in watts, or one of a few named steps where watts can't be set (Windows' power
/// mode). Lower saves battery and heat; higher runs games faster.
/// </summary>
public interface IPowerLimit
{
    /// <summary>How it's set, for Settings and the logs: "ASUS firmware", "RyzenAdj", "Steam Deck GPU limit"…</summary>
    string Method { get; }
    int Min { get; }
    int Max { get; }
    int Default { get; }
    /// <summary>Names for each value from Min to Max, when they aren't watts (Windows' power mode).</summary>
    IReadOnlyList<string>? StepNames { get; }
    ControlState State { get; }
    /// <summary>What to do or why it can't, when it isn't Ready.</summary>
    string? Hint { get; }
    /// <summary>Sets it. Null when it worked, else what went wrong.</summary>
    Task<string?> SetAsync(int value);
    /// <summary>The one-time setup (a password prompt). Null when it worked.</summary>
    Task<string?> SetUpAsync();
}

public static class PowerLimits
{
    /// <summary>"15 W", or the step's name.</summary>
    public static string Describe(this IPowerLimit l, int value) =>
        l.StepNames is { } n && value - l.Min is var i && i >= 0 && i < n.Count ? n[i] : $"{value} W";

    /// <summary>The way to set this handheld's power limit (null: not a handheld, or a Mac).</summary>
    public static IPowerLimit? For(HandheldDevice? device)
    {
        if (device is null) return null;
        // Pretending to be a handheld on a Mac (XSTREAM_HANDHELD, for screenshots): a slider that sets nothing.
        if (OperatingSystem.IsMacOS()) return Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 } ? new PretendLimit(device) : null;
        if (OperatingSystem.IsWindows())
        {
            if (device.Maker == HandheldMaker.Asus) return new AsusAcpiLimit(device);
            if (device.Maker == HandheldMaker.Lenovo) return new HelperLimit(device, "lenovo", "Lenovo firmware");
            if (device.Cpu == CpuMaker.Amd && RyzenAdj.FindWindows() is not null) return new HelperLimit(device, "ryzenadj", "RyzenAdj");
            return new WindowsPowerMode(device.Cpu == CpuMaker.Amd
                ? "Watts need RyzenAdj: put ryzenadj.exe in " + RyzenAdj.ToolsFolder + " (Vexel doesn't include it: its driver is flagged by Windows Defender)."
                : null);
        }
        if (OperatingSystem.IsLinux()) return SysfsLimit.Find(device) ?? (IPowerLimit?)RyzenAdjLinux.Find(device)
            ?? new NoLimit("This handheld's power limit isn't reachable here. Installing ryzenadj (AMD) lets Vexel set it.");
        return null;
    }
}

/// <summary>A pretend power limit (previews on a computer that isn't a handheld): remembers the value, sets nothing.</summary>
internal sealed class PretendLimit(HandheldDevice d) : IPowerLimit
{
    public string Method => "pretend";
    public int Min => d.MinWatts;
    public int Max => d.MaxWatts;
    public int Default => d.DefaultWatts;
    public IReadOnlyList<string>? StepNames => null;
    public ControlState State => ControlState.Ready;
    public string? Hint => null;
    public Task<string?> SetAsync(int value) => Task.FromResult<string?>(null);
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);
}

/// <summary>Nothing to set, and why.</summary>
internal sealed class NoLimit(string hint) : IPowerLimit
{
    public string Method => "none";
    public int Min => 0;
    public int Max => 0;
    public int Default => 0;
    public IReadOnlyList<string>? StepNames => null;
    public ControlState State => ControlState.Unavailable;
    public string? Hint => hint;
    public Task<string?> SetAsync(int value) => Task.FromResult<string?>(hint);
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(hint);
}

/// <summary>
/// ROG Ally family on Windows: the power limits through ASUS's ACPI driver (\\.\ATKACPI, the way G-Helper sets them),
/// no admin rights or extra driver. Armoury Crate may set its own again when its operating mode changes.
/// </summary>
internal sealed class AsusAcpiLimit(HandheldDevice d) : IPowerLimit
{
    // asus-wmi device ids: sustained (SPL), slow boost (sPPT), fast boost (fPPT).
    internal const uint Spl = 0x001200A3, Sppt = 0x001200A0, Fppt = 0x001200C1;
    private const uint Devs = 0x53564544; // "DEVS": set a device
    private const uint ControlCode = 0x0022240C;

    public string Method => "ASUS firmware";
    public int Min => d.MinWatts;
    public int Max => d.MaxWatts;
    public int Default => d.DefaultWatts;
    public IReadOnlyList<string>? StepNames => null;
    public ControlState State => ControlState.Ready;
    public string? Hint => "Armoury Crate can change it back when you switch its operating mode.";
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);

    public Task<string?> SetAsync(int watts) => Task.Run<string?>(() =>
    {
        if (!OperatingSystem.IsWindows()) return "Windows only";
        watts = Math.Clamp(watts, Min, Max);
        using var h = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
        if (h.IsInvalid) return "ASUS's ACPI driver isn't there (is the ASUS System Control Interface installed?)";
        foreach (var id in new[] { Spl, Sppt, Fppt })
        {
            var buf = Command(id, (uint)watts);
            var output = new byte[16];
            if (!DeviceIoControl(h, ControlCode, buf, (uint)buf.Length, output, (uint)output.Length, out _, IntPtr.Zero))
                return $"ASUS firmware refused the limit (error {Marshal.GetLastWin32Error()})";
        }
        return null;
    });

    /// <summary>The driver's buffer: method id, argument length, then the device id and its value.</summary>
    internal static byte[] Command(uint device, uint value)
    {
        var buf = new byte[16];
        BitConverter.GetBytes(Devs).CopyTo(buf, 0);
        BitConverter.GetBytes(8u).CopyTo(buf, 4);
        BitConverter.GetBytes(device).CopyTo(buf, 8);
        BitConverter.GetBytes(value).CopyTo(buf, 12);
        return buf;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, byte[] input, uint inputSize, byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
}

/// <summary>
/// Windows power limits that need admin rights (Legion Go's Lenovo firmware, RyzenAdj on other AMD handhelds): sent to
/// Vexel's helper, started once with Windows' admin prompt (see <see cref="ElevatedHelper"/>).
/// </summary>
internal sealed class HelperLimit(HandheldDevice d, string kind, string method) : IPowerLimit
{
    public string Method => method;
    public int Min => d.MinWatts;
    public int Max => d.MaxWatts;
    public int Default => d.DefaultWatts;
    public IReadOnlyList<string>? StepNames => null;
    public ControlState State => ElevatedHelper.Running ? ControlState.Ready : ControlState.NeedsSetup;
    public string? Hint => ElevatedHelper.Running ? null : "Windows asks for permission once each time Vexel starts.";
    public Task<string?> SetUpAsync() => ElevatedHelper.StartAsync();
    public async Task<string?> SetAsync(int watts)
    {
        if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } e) return e;
        return await ElevatedHelper.SendAsync($"{kind} {Math.Clamp(watts, Min, Max)}");
    }
}

/// <summary>
/// Windows' own power mode (Best power efficiency / Balanced / Best performance), for handhelds whose watts Vexel can't
/// set (Intel ones like the MSI Claw; AMD ones without RyzenAdj). No admin rights needed.
/// </summary>
internal sealed class WindowsPowerMode(string? hint) : IPowerLimit
{
    private static readonly Guid[] Modes =
    [
        new("961cc777-2547-4f9d-8174-7d86181b8a7a"), // best power efficiency
        Guid.Empty,                                  // balanced
        new("ded574b5-45a0-4f42-8737-46345c09c238"), // best performance
    ];

    public string Method => "Windows power mode";
    public int Min => 0;
    public int Max => 2;
    public int Default => 1;
    public IReadOnlyList<string>? StepNames { get; } = ["Battery saver", "Balanced", "Best performance"];
    public ControlState State => ControlState.Ready;
    public string? Hint => hint;
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);

    public Task<string?> SetAsync(int value)
    {
        if (!OperatingSystem.IsWindows()) return Task.FromResult<string?>("Windows only");
        try
        {
            uint r = PowerSetActiveOverlayScheme(Modes[Math.Clamp(value, 0, 2)]);
            return Task.FromResult(r == 0 ? null : $"Windows refused the power mode (error {r})");
        }
        catch (EntryPointNotFoundException) { return Task.FromResult<string?>("This version of Windows has no power modes"); }
    }

    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveOverlayScheme(Guid scheme);
}

/// <summary>
/// Linux: the power limit through the kernel's own files. Tried in this order: the firmware's limits (ROG Ally with
/// asus-armoury or asus-wmi, Legion Go with lenovo-wmi-other), Intel's RAPL (MSI Claw), then the AMD GPU driver's
/// power cap (the Steam Deck, and other AMD handhelds that allow it). Writing them needs root, so a one-time setup
/// (one password prompt) lets this user write them from then on, across restarts.
/// </summary>
internal sealed class SysfsLimit : IPowerLimit
{
    private readonly HandheldDevice _d;
    private readonly IReadOnlyList<(string File, long Scale)> _files;
    private readonly string? _profile; // platform_profile to switch to "custom" first (Lenovo)

    private SysfsLimit(HandheldDevice d, string method, IReadOnlyList<(string, long)> files, int? min = null, int? max = null, string? profile = null)
    {
        _d = d;
        Method = method;
        _files = files;
        _profile = profile;
        Min = min is > 0 ? min.Value : d.MinWatts;
        Max = max is > 0 ? max.Value : d.MaxWatts;
        if (Max <= Min) Max = d.MaxWatts;
    }

    public string Method { get; }
    public int Min { get; }
    public int Max { get; }
    public int Default => Math.Clamp(_d.DefaultWatts, Min, Max);
    public IReadOnlyList<string>? StepNames => null;
    public IReadOnlyList<string> Files => _files.Select(f => f.File).ToList();
    private bool? _writable;
    public ControlState State => (_writable ??= _files.All(f => HostShell.CanWrite(f.File))) ? ControlState.Ready : ControlState.NeedsSetup;
    public string? Hint => State == ControlState.Ready ? null
        : SteamDeckHint + "Setting it needs root once: Vexel asks for your password (Desktop Mode on a Deck: set one first with passwd).";
    private string SteamDeckHint => _d.Maker == HandheldMaker.Valve ? "Steam's own TDP limit, if you turn it on in Game Mode, takes over from Vexel's. " : "";

    public async Task<string?> SetUpAsync()
    {
        var e = await LinuxPowerSetup.RunAsync();
        _writable = null;
        return e;
    }

    public Task<string?> SetAsync(int watts) => Task.Run(() =>
    {
        watts = Math.Clamp(watts, Min, Max);
        if (_profile is not null && HostShell.Read(_profile) != "custom") HostShell.Write(_profile, "custom");
        foreach (var (file, scale) in _files)
            if (HostShell.Write(file, (watts * scale).ToString()) is { } err)
            {
                _writable = null;
                return $"Couldn't set the power limit: {err}";
            }
        return (string?)null;
    });

    public static SysfsLimit? Find(HandheldDevice d)
    {
        // Firmware attributes (asus-armoury, lenovo-wmi-other): ppt_pl1_spl, ppt_pl2_sppt, ppt_pl3_fppt in watts.
        foreach (var spl in HostShell.Glob("/sys/class/firmware-attributes/*/attributes/ppt_pl1_spl/current_value"))
        {
            string attrs = Path.GetDirectoryName(Path.GetDirectoryName(spl))!;
            var files = new List<(string, long)> { (spl, 1) };
            foreach (var other in new[] { "ppt_pl2_sppt", "ppt_pl3_fppt", "ppt_fppt" })
                if (File.Exists(Path.Combine(attrs, other, "current_value"))) files.Add((Path.Combine(attrs, other, "current_value"), 1));
            int? Int(string f) => int.TryParse(HostShell.Read(Path.Combine(attrs, "ppt_pl1_spl", f)), out var v) ? v : null;
            bool lenovo = attrs.Contains("lenovo", StringComparison.OrdinalIgnoreCase);
            return new SysfsLimit(d, lenovo ? "Lenovo firmware" : "ASUS firmware", files, Int("min_value"), Int("max_value"),
                lenovo && File.Exists("/sys/firmware/acpi/platform_profile") ? "/sys/firmware/acpi/platform_profile" : null);
        }
        // Older asus-wmi: the same three, straight on the platform device.
        const string asus = "/sys/devices/platform/asus-nb-wmi";
        if (File.Exists(Path.Combine(asus, "ppt_pl1_spl")))
            return new SysfsLimit(d, "ASUS firmware", new[] { "ppt_pl1_spl", "ppt_pl2_sppt", "ppt_fppt" }
                .Where(f => File.Exists(Path.Combine(asus, f))).Select(f => (Path.Combine(asus, f), 1L)).ToList());
        // Intel RAPL (MSI Claw on Linux): long and short term limits in microwatts.
        if (d.Cpu == CpuMaker.Intel && File.Exists("/sys/class/powercap/intel-rapl:0/constraint_0_power_limit_uw"))
            return new SysfsLimit(d, "Intel RAPL", new[] { "constraint_0_power_limit_uw", "constraint_1_power_limit_uw" }
                .Select(f => "/sys/class/powercap/intel-rapl:0/" + f).Where(File.Exists).Select(f => (f, 1_000_000L)).ToList());
        // The AMD GPU driver's power cap in microwatts (the Steam Deck: power1 sustained, power2 boost).
        foreach (var name in HostShell.Glob("/sys/class/hwmon/hwmon*/name"))
        {
            if (HostShell.Read(name) != "amdgpu") continue;
            string dir = Path.GetDirectoryName(name)!;
            string cap = Path.Combine(dir, "power1_cap");
            if (!File.Exists(cap)) continue;
            long? Uw(string f) => long.TryParse(HostShell.Read(Path.Combine(dir, f)), out var v) && v > 0 ? v : null;
            if (Uw("power1_cap_max") is not { } max) continue;
            var files = new List<(string, long)> { (cap, 1_000_000) };
            if (File.Exists(Path.Combine(dir, "power2_cap"))) files.Add((Path.Combine(dir, "power2_cap"), 1_000_000));
            int maxW = (int)(max / 1_000_000);
            int? minW = Uw("power1_cap_min") is { } mn ? Math.Max(1, (int)(mn / 1_000_000)) : null;
            return new SysfsLimit(d, d.Maker == HandheldMaker.Valve ? "Steam Deck power limit" : "AMD GPU power limit", files, minW ?? d.MinWatts, Math.Min(maxW, d.MaxWatts + 5));
        }
        return null;
    }
}

/// <summary>Linux AMD handhelds with none of the kernel's limits: ryzenadj, allowed without a password by the setup.</summary>
internal sealed class RyzenAdjLinux(HandheldDevice d, string path) : IPowerLimit
{
    public string Method => "RyzenAdj";
    public int Min => d.MinWatts;
    public int Max => d.MaxWatts;
    public int Default => d.DefaultWatts;
    public IReadOnlyList<string>? StepNames => null;
    private bool? _ready;
    public ControlState State => (_ready ??= HostShell.Run("sudo", ["-n", path, "--info"], 5000) is { Code: 0 }) ? ControlState.Ready : ControlState.NeedsSetup;
    public string? Hint => State == ControlState.Ready ? null : "RyzenAdj needs root: Vexel asks for your password once to allow it.";
    public async Task<string?> SetUpAsync() { var e = await LinuxPowerSetup.RunAsync(path); _ready = null; return e; }
    public Task<string?> SetAsync(int watts) => Task.Run(() =>
    {
        var r = HostShell.Run("sudo", ["-n", path, .. RyzenAdj.Args(Math.Clamp(watts, Min, Max))]);
        return r is { Code: 0 } ? null : "RyzenAdj failed: " + (r?.Output ?? "couldn't start it");
    });

    public static RyzenAdjLinux? Find(HandheldDevice d)
    {
        if (d.Cpu != CpuMaker.Amd) return null;
        foreach (var p in new[] { "/usr/bin/ryzenadj", "/usr/local/bin/ryzenadj", "/usr/sbin/ryzenadj" })
            if (HostShell.InFlatpak ? HostShell.Run("test", ["-x", p], 3000) is { Code: 0 } : File.Exists(p)) return new RyzenAdjLinux(d, p);
        return null;
    }
}

/// <summary>RyzenAdj, the open-source tool that sets AMD processors' power limits.</summary>
public static class RyzenAdj
{
    /// <summary>Where Vexel looks for ryzenadj.exe first on Windows.</summary>
    public static string ToolsFolder => Path.Combine(Config.AppPaths.Root, "tools", "ryzenadj");

    /// <summary>Sustained, slow and fast limits all at this many watts (RyzenAdj takes milliwatts).</summary>
    public static string[] Args(int watts)
    {
        int mw = watts * 1000;
        return [$"--stapm-limit={mw}", $"--slow-limit={mw}", $"--fast-limit={mw}"];
    }

    public static string? FindWindows()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var places = new List<string>
        {
            Path.Combine(ToolsFolder, "ryzenadj.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RyzenAdj", "ryzenadj.exe"),
        };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            places.Add(Path.Combine(dir.Trim(), "ryzenadj.exe"));
        return places.FirstOrDefault(File.Exists);
    }
}

/// <summary>
/// The one-time Linux setup, run as root through pkexec (one password prompt): a small boot script that lets this
/// user's group write the power-limit, platform-profile and backlight files, run now and at every start (sysfs
/// permissions don't survive a restart); an allowance to run ryzenadj without a password, when it's needed; and
/// access to the ROG Ally's extra buttons.
/// </summary>
public static class LinuxPowerSetup
{
    public const string Script = "/etc/vexel/power-permissions.sh";

    public static string ScriptText(int gid) => $$"""
        #!/bin/sh
        # Vexel: lets the signed-in user's group set the power limit and screen brightness (Vexel's quick menu).
        for f in /sys/class/hwmon/hwmon*/power1_cap /sys/class/hwmon/hwmon*/power2_cap \
                 /sys/class/firmware-attributes/*/attributes/ppt_*/current_value \
                 /sys/devices/platform/asus-nb-wmi/ppt_* /sys/firmware/acpi/platform_profile \
                 /sys/class/powercap/intel-rapl:0/constraint_*_power_limit_uw /sys/class/backlight/*/brightness; do
            [ -e "$f" ] && chgrp {{gid}} "$f" && chmod g+w "$f"
        done
        exit 0
        """;

    public static Task<string?> RunAsync(string? ryzenadj = null) => Task.Run(() =>
    {
        if (!OperatingSystem.IsLinux()) return "Linux only";
        var who = HostShell.Run("id", ["-un"], 3000)?.Output.Trim();
        var gid = HostShell.Run("id", ["-g"], 3000)?.Output.Trim();
        if (string.IsNullOrEmpty(who) || !int.TryParse(gid, out int g)) return "Couldn't tell who you are";
        string unit = """
            [Unit]
            Description=Vexel power and brightness permissions
            [Service]
            Type=oneshot
            ExecStart=/bin/sh /etc/vexel/power-permissions.sh
            [Install]
            WantedBy=multi-user.target
            """;
        string udev = "SUBSYSTEM==\"hidraw\", ATTRS{idVendor}==\"0b05\", ATTRS{idProduct}==\"1abe|1b4c\", TAG+=\"uaccess\"\n";
        var sh = new System.Text.StringBuilder();
        sh.AppendLine("set -e; mkdir -p /etc/vexel");
        sh.AppendLine($"cat > {Script} <<'VEXEL_EOF'\n{ScriptText(g)}\nVEXEL_EOF");
        sh.AppendLine($"chmod 755 {Script}");
        sh.AppendLine($"cat > /etc/systemd/system/vexel-power.service <<'VEXEL_EOF'\n{unit}\nVEXEL_EOF");
        sh.AppendLine("systemctl daemon-reload >/dev/null 2>&1 || true; systemctl enable vexel-power.service >/dev/null 2>&1 || true");
        sh.AppendLine($"cat > /etc/udev/rules.d/71-vexel-handheld.rules <<'VEXEL_EOF'\n{udev}VEXEL_EOF");
        sh.AppendLine("udevadm control --reload >/dev/null 2>&1 || true; udevadm trigger --subsystem-match=hidraw >/dev/null 2>&1 || true");
        if (ryzenadj is not null && System.Text.RegularExpressions.Regex.IsMatch(who, "^[a-z_][a-z0-9_.-]*$"))
            sh.AppendLine($"printf '%s\\n' '{who} ALL=(root) NOPASSWD: {ryzenadj}' > /etc/sudoers.d/vexel-ryzenadj; chmod 440 /etc/sudoers.d/vexel-ryzenadj");
        sh.AppendLine($"/bin/sh {Script}");
        var r = HostShell.Run("pkexec", ["/bin/sh", "-c", sh.ToString()], 120_000);
        return r switch
        {
            null => "pkexec isn't installed, so Vexel can't ask for your password",
            { Code: 0 } => null,
            { Code: 126 or 127 } => "The password prompt was cancelled (or there's no password prompt here: on a Deck, use Desktop Mode)",
            var x => "Setup failed: " + x.Value.Output,
        };
    });
}
