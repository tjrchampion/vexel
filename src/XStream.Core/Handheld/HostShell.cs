using System.Diagnostics;

namespace XStream.Core.Handheld;

/// <summary>
/// Running programs and writing system files for the power and brightness controls. Inside Vexel's Flatpak, both go to
/// the host through flatpak-spawn (the sandbox sees /sys read-only and has none of the host's tools).
/// </summary>
internal static class HostShell
{
    public static bool InFlatpak => Local.LocalPaths.InFlatpak;

    /// <summary>Runs a program (on the host from the Flatpak); its exit code and output, or null if it couldn't start.</summary>
    public static (int Code, string Output)? Run(string file, IEnumerable<string> args, int timeoutMs = 10_000, string? input = null)
    {
        var list = args.ToList();
        ProcessStartInfo psi;
        if (InFlatpak && !file.StartsWith("flatpak", StringComparison.Ordinal))
        {
            psi = new ProcessStartInfo("flatpak-spawn", ["--host", file, .. list]);
        }
        else psi = new ProcessStartInfo(file, list);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = input is not null;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            if (input is not null) { p.StandardInput.Write(input); p.StandardInput.Close(); }
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
            return (p.ExitCode, (output.Result + error.Result).Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return null; }
    }

    /// <summary>The same, always outside Vexel's Flatpak (flatpak itself is out there too).</summary>
    public static (int Code, string Output)? RunOnHost(string file, IEnumerable<string> args, int timeoutMs) =>
        InFlatpak ? Run("flatpak-spawn", ["--host", file, .. args], timeoutMs) : Run(file, args, timeoutMs);

    /// <summary>Writes a value to a system file (sysfs). Null when it worked, else why not.</summary>
    public static string? Write(string path, string value)
    {
        if (InFlatpak)
        {
            var r = Run("sh", ["-c", "printf %s \"$1\" > \"$2\"", "sh", value, path]);
            return r is { Code: 0 } ? null : r?.Output is { Length: > 0 } o ? o : "couldn't write " + path;
        }
        try { File.WriteAllText(path, value); return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }

    /// <summary>Can this user write the file (without asking for a password)?</summary>
    public static bool CanWrite(string path)
    {
        if (InFlatpak) return Run("test", ["-w", path], 3000) is { Code: 0 };
        try
        {
            if (!File.Exists(path)) return false;
            using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch { return false; }
    }

    public static string? Read(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch { return InFlatpak && Run("cat", [path], 3000) is { Code: 0 } r ? r.Output : null; }
    }

    /// <summary>Paths matching a simple pattern with * in folder or file names (sysfs has no recursion worth doing).</summary>
    public static IEnumerable<string> Glob(string pattern)
    {
        var parts = pattern.Split('/', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> paths = ["/"];
        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            bool last = i == parts.Length - 1;
            paths = paths.SelectMany(dir =>
            {
                try
                {
                    if (!part.Contains('*')) { var p = Path.Combine(dir, part); return Path.Exists(p) ? [p] : Array.Empty<string>(); }
                    var entries = last ? Directory.GetFileSystemEntries(dir, part) : Directory.GetDirectories(dir, part);
                    Array.Sort(entries, StringComparer.Ordinal);
                    return entries;
                }
                catch { return []; }
            }).ToList();
        }
        return paths;
    }
}
