using System.Text.Json;
using XStream.Core.Config;

namespace XStream.Core.Handheld;

/// <summary>
/// Windows, ROG Ally: Armoury Crate's background services, which answer the Armoury Crate button by opening Armoury Crate
/// over everything. While Vexel has the button they can be paused (set to start only when asked, and stopped), the way
/// G-Helper's "Stop services" does; turning the button back over to Armoury Crate starts them again with the start type
/// they had. What was changed is saved (button-services.json in Vexel's folder), so it's put back even after a crash or an update.
/// Vexel's own power and fan controls talk to ASUS's ACPI driver, not to these services, so they keep working.
/// </summary>
public static class MakerServices
{
    /// <summary>One service as it was before Vexel paused it: 2 automatic, 3 manual, 4 disabled; delayed start.</summary>
    public sealed record Saved(string Name, int Start, bool Delayed);

    private static string StateFile => Path.Combine(AppPaths.Root, "button-services.json");

    /// <summary>Only services whose name starts with this are ever touched (the helper checks too). Public for tests.</summary>
    public static bool IsMakerService(string name) =>
        name.StartsWith("ArmouryCrate", StringComparison.OrdinalIgnoreCase) && name.Length < 64 && name.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>Is Armoury Crate installed (any of its services)?</summary>
    public static bool Present => OperatingSystem.IsWindows() && Find().Count > 0;

    /// <summary>Paused by Vexel now (and to be put back when the button is handed back).</summary>
    public static bool Paused => Load().Count > 0;

    /// <summary>Armoury Crate's services and how they start, read from the registry (no admin needed).</summary>
    public static List<Saved> Find()
    {
        var list = new List<Saved>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            if (root is null) return list;
            foreach (var name in root.GetSubKeyNames().Where(IsMakerService))
            {
                using var k = root.OpenSubKey(name);
                if (k?.GetValue("Start") is not int start || k.GetValue("ImagePath") is null) continue; // not a service (a driver's leftovers)
                list.Add(new Saved(name, start, k.GetValue("DelayedAutostart") is int d && d != 0));
            }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Pauses them (one admin prompt). Null when it worked or there was nothing to pause, else why not. The ones already
    /// paused by Vexel keep their saved start type (it's the one from before Vexel touched them).
    /// </summary>
    public static async Task<string?> PauseAsync(Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var found = await Task.Run(Find);
        if (found.Count == 0) return null;
        if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } no) return no;
        var saved = Load();
        string? error = null;
        foreach (var s in found)
        {
            if (saved.All(x => x.Name != s.Name)) { saved.Add(s); Save(saved); } // saved first: a crash mid-way still puts it back
            if (await ElevatedHelper.SendAsync("maker-service-pause " + s.Name) is { } why) { error ??= why; log?.Invoke($"Handheld buttons: couldn't pause {s.Name}: {why}"); }
            else log?.Invoke($"Handheld buttons: paused {s.Name} (it started {Describe(s)})");
        }
        return error;
    }

    /// <summary>Starts them again as they were. Null when it worked (or nothing was paused), else why not.</summary>
    public static async Task<string?> RestoreAsync(Action<string>? log = null)
    {
        var saved = Load();
        if (saved.Count == 0 || !OperatingSystem.IsWindows()) return null;
        if (!ElevatedHelper.Running && await ElevatedHelper.StartAsync() is { } no) return no;
        string? error = null;
        foreach (var s in saved.ToList())
        {
            if (await ElevatedHelper.SendAsync($"maker-service-restore {s.Name} {s.Start} {(s.Delayed ? 1 : 0)}") is { } why)
            { error ??= why; log?.Invoke($"Handheld buttons: couldn't start {s.Name} again: {why}"); continue; }
            saved.Remove(s);
            Save(saved);
            log?.Invoke($"Handheld buttons: {s.Name} back as it was ({Describe(s)})");
        }
        return error;
    }

    private static string Describe(Saved s) => s.Start switch { 2 => s.Delayed ? "automatically, delayed" : "automatically", 3 => "when asked", 4 => "never (disabled)", _ => "type " + s.Start };

    /// <summary>
    /// The helper's side (admin): "maker-service-pause NAME" or "maker-service-restore NAME START DELAYED". Null when it
    /// worked, else the error. Only Armoury Crate's services, only these start types.
    /// </summary>
    internal static string? Do(string[] parts, Func<string, IEnumerable<string>, string?> run)
    {
        if (parts.Length < 2 || !IsMakerService(parts[1])) return "not a service Vexel pauses";
        string name = parts[1];
        static bool Fine(string? r) => r is null || r.Contains("1062") || r.Contains("1056"); // already stopped / already running
        if (parts[0] == "maker-service-pause" && parts.Length == 2)
        {
            var r = run("sc.exe", ["config", name, "start=", "demand"]);
            if (r is not null) return r;
            var s = run("sc.exe", ["stop", name]);
            return Fine(s) ? null : s;
        }
        if (parts[0] == "maker-service-restore" && parts.Length == 4 && int.TryParse(parts[2], out int start) && start is 2 or 3 or 4)
        {
            string type = start switch { 2 => parts[3] == "1" ? "delayed-auto" : "auto", 3 => "demand", _ => "disabled" };
            var r = run("sc.exe", ["config", name, "start=", type]);
            if (r is not null) return r;
            if (start == 4) return null;
            var s = run("sc.exe", ["start", name]);
            return Fine(s) ? null : s;
        }
        return "bad command";
    }

    private static List<Saved> Load()
    {
        try { return File.Exists(StateFile) ? JsonSerializer.Deserialize<List<Saved>>(File.ReadAllText(StateFile)) ?? [] : []; }
        catch { return []; }
    }

    private static void Save(List<Saved> list)
    {
        try
        {
            if (list.Count == 0) { File.Delete(StateFile); return; }
            File.WriteAllText(StateFile, JsonSerializer.Serialize(list));
        }
        catch { }
    }
}
