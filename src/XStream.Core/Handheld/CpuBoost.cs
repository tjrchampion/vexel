namespace XStream.Core.Handheld;

/// <summary>
/// The processor's boost (running above its base speed when it can). Off: cooler, quieter and longer on battery, at a
/// little speed; many games barely notice. Windows: the power plan's "processor performance boost mode" (no admin
/// needed); Linux: the kernel's boost switch (the one-time setup lets you write it). Not on a Mac.
/// </summary>
public interface ICpuBoost
{
    string Method { get; }
    ControlState State { get; }
    bool? Get();
    Task<string?> SetAsync(bool on);
    Task<string?> SetUpAsync();
}

public static class CpuBoost
{
    public static ICpuBoost? ForThisComputer()
    {
        if (OperatingSystem.IsWindows()) return new WindowsCpuBoost();
        if (OperatingSystem.IsLinux()) return LinuxCpuBoost.Find();
        return null;
    }

    /// <summary>powercfg /q's two values (AC then battery), "0x00000002": the last two hex numbers. Public for tests.</summary>
    public static (int Ac, int Dc)? ParsePowercfg(string? text)
    {
        if (text is null) return null;
        var hex = System.Text.RegularExpressions.Regex.Matches(text, @"0x([0-9a-fA-F]{8})").Select(m => Convert.ToInt32(m.Groups[1].Value, 16)).ToList();
        return hex.Count >= 2 ? (hex[^2], hex[^1]) : null;
    }
}

internal sealed class WindowsCpuBoost : ICpuBoost
{
    private int _onValue = 2; // "aggressive", Windows' usual; or whatever it was before Vexel turned it off
    public string Method => "Windows power plan";
    public ControlState State => ControlState.Ready;
    public Task<string?> SetUpAsync() => Task.FromResult<string?>(null);

    private static (int Code, string Output)? Powercfg(params string[] args) => HostShell.Run("powercfg.exe", args, 8000);

    public bool? Get() => CpuBoost.ParsePowercfg(Powercfg("/q", "SCHEME_CURRENT", "SUB_PROCESSOR", "PERFBOOSTMODE")?.Output) is { } v ? v.Ac != 0 : null;

    public Task<string?> SetAsync(bool on) => Task.Run(() =>
    {
        if (!on && CpuBoost.ParsePowercfg(Powercfg("/q", "SCHEME_CURRENT", "SUB_PROCESSOR", "PERFBOOSTMODE")?.Output) is { Ac: > 0 } before) _onValue = before.Ac;
        string value = on ? _onValue.ToString() : "0";
        foreach (var which in new[] { "/setacvalueindex", "/setdcvalueindex" })
        {
            var r = Powercfg(which, "SCHEME_CURRENT", "SUB_PROCESSOR", "PERFBOOSTMODE", value);
            if (r is not { Code: 0 }) return "Windows refused the boost setting: " + (r?.Output.Trim() ?? "powercfg didn't start");
        }
        return Powercfg("/setactive", "SCHEME_CURRENT") is { Code: 0 } ? null : "Windows didn't apply the boost setting";
    });
}

internal sealed class LinuxCpuBoost(IReadOnlyList<string> files) : ICpuBoost
{
    public string Method => "Linux cpufreq";
    private bool? _writable;
    public ControlState State => (_writable ??= files.All(HostShell.CanWrite)) ? ControlState.Ready : ControlState.NeedsSetup;
    public bool? Get() => HostShell.Read(files[0]) is { } v ? v.Trim() == "1" : null;

    public Task<string?> SetAsync(bool on) => Task.Run(() =>
    {
        foreach (var f in files)
            if (HostShell.Write(f, on ? "1" : "0") is { } err) { _writable = null; return "Couldn't change the boost: " + err; }
        return (string?)null;
    });

    public async Task<string?> SetUpAsync() { var e = await LinuxPowerSetup.RunAsync(); _writable = null; return e; }

    /// <summary>The global switch (acpi-cpufreq, intel_pstate's no_turbo is the other way round) or amd-pstate's per-policy ones.</summary>
    public static LinuxCpuBoost? Find()
    {
        const string global = "/sys/devices/system/cpu/cpufreq/boost";
        if (File.Exists(global)) return new LinuxCpuBoost([global]);
        var each = HostShell.Glob("/sys/devices/system/cpu/cpufreq/policy*/boost").ToList();
        return each.Count > 0 ? new LinuxCpuBoost(each) : null;
    }
}
