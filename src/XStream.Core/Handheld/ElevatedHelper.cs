using System.Diagnostics;
using System.IO.Pipes;

namespace XStream.Core.Handheld;

/// <summary>
/// Windows: power limits that need admin rights (Legion Go's Lenovo firmware, RyzenAdj) go to a copy of Vexel started
/// once with Windows' admin prompt ("--power-helper"). Vexel opens a pipe with a random name and the helper connects to
/// it (an admin process can open a pipe its own user made), so nothing else can talk to it. The helper takes only
/// fixed commands ("lenovo 15", "maker-service-pause ArmouryCrateService" (Armoury Crate's services only), "ryzenadj 15", "lenovo-mode 2", "lenovo-fan 1", and for the gaming boost "service-stop WSearch" for a fixed few services),
/// finds RyzenAdj itself, and exits when Vexel does.
/// </summary>
public static class ElevatedHelper
{
    public const string Arg = "--power-helper";
    private static NamedPipeServerStream? _pipe;
    private static StreamReader? _reader;
    private static StreamWriter? _writer;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool Running => _pipe is { IsConnected: true };

    /// <summary>Starts the helper (Windows asks for permission). Null when it's running.</summary>
    public static async Task<string?> StartAsync()
    {
        if (!OperatingSystem.IsWindows()) return "Windows only";
        await Gate.WaitAsync();
        try
        {
            if (Running) return null;
            _pipe?.Dispose();
            string name = "vexel-power-" + Guid.NewGuid().ToString("N");
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            string exe = Environment.ProcessPath ?? "";
            try
            {
                Process.Start(new ProcessStartInfo(exe, [Arg, name, Environment.ProcessId.ToString()]) { UseShellExecute = true, Verb = "runas" });
            }
            catch (System.ComponentModel.Win32Exception) { pipe.Dispose(); return "Windows didn't give permission, so the power limit can't be changed."; }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await pipe.WaitForConnectionAsync(cts.Token); }
            catch (OperationCanceledException) { pipe.Dispose(); return "Vexel's power helper didn't start."; }
            _pipe = pipe;
            _reader = new StreamReader(pipe);
            _writer = new StreamWriter(pipe) { AutoFlush = true };
            return null;
        }
        finally { Gate.Release(); }
    }

    /// <summary>One command; null when it worked, else the helper's error.</summary>
    public static async Task<string?> SendAsync(string command)
    {
        await Gate.WaitAsync();
        try
        {
            if (_writer is null || _reader is null || !Running) return "Vexel's power helper isn't running.";
            await _writer.WriteLineAsync(command);
            var reply = await _reader.ReadLineAsync();
            return reply == "ok" ? null : reply ?? "Vexel's power helper stopped.";
        }
        catch (IOException) { return "Vexel's power helper stopped."; }
        finally { Gate.Release(); }
    }

    /// <summary>The helper itself (in the admin copy of Vexel): connects back and does what it's told until Vexel goes.</summary>
    public static int Run(string pipeName, string parentPid)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            pipe.Connect(15_000);
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe) { AutoFlush = true };
            if (int.TryParse(parentPid, out int pid))
                _ = Task.Run(() => { try { Process.GetProcessById(pid).WaitForExit(); } catch { } FrameCounter.End(); Environment.Exit(0); });
            while (reader.ReadLine() is { } line)
            {
                string reply;
                try { reply = Do(line) ?? "ok"; }
                catch (Exception e) { reply = e.Message; }
                writer.WriteLine(reply.Replace('\n', ' '));
            }
            return 0;
        }
        catch { return 1; }
    }

    private static string? Do(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // The gaming boost: pause or resume one of a fixed few background services.
        if (parts.Length == 2 && parts[0] is "service-stop" or "service-start")
        {
            if (!Boost.GameBoost.Services.Any(s => s.Name == parts[1])) return "not a service Vexel pauses";
            var r = RunTool("sc.exe", [parts[0] == "service-stop" ? "stop" : "start", parts[1]]);
            return r is null || r.Contains("1062") || r.Contains("1056") ? null : r; // already stopped / already running
        }
        // ROG Ally: Armoury Crate's services paused while Vexel has its button, and put back (MakerServices).
        if (parts[0] is "maker-service-pause" or "maker-service-restore") return MakerServices.Do(parts, RunTool);
        // Legion Go: Lenovo's own modes (1 quiet, 2 balanced, 3 performance) and the fan at full speed (1) or not (0).
        if (parts.Length == 2 && parts[0] is "lenovo-mode" or "lenovo-fan" && int.TryParse(parts[1], out int n))
        {
            string call = parts[0] == "lenovo-mode"
                ? n is >= 1 and <= 3 ? $"$g = Get-CimInstance -Namespace root/WMI -ClassName LENOVO_GAMEZONE_DATA; Invoke-CimMethod -InputObject $g -MethodName SetSmartFanMode -Arguments @{{Data={n}}} | Out-Null" : ""
                : n is 0 or 1 ? $"$f = Get-CimInstance -Namespace root/WMI -ClassName LENOVO_FAN_METHOD; Invoke-CimMethod -InputObject $f -MethodName Fan_Set_FullSpeed -Arguments @{{Status={n}}} | Out-Null" : "";
            if (call.Length == 0) return "bad command";
            return RunTool("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; " + call]);
        }
        if (line == "claw-button 1") return ClawButton();
        if (parts.Length == 2 && parts[0] == "fps" && uint.TryParse(parts[1], out uint pid)) return "fps " + FrameCounter.Read(pid);
        if (parts.Length != 2 || !int.TryParse(parts[1], out int watts) || watts is < 3 or > 60) return "bad command";
        switch (parts[0])
        {
            case "lenovo":
                // Custom mode first (the firmware ignores limits in its own modes), then sustained, slow and fast limits.
                string script = $$"""
                    $ErrorActionPreference = 'Stop'
                    $g = Get-CimInstance -Namespace root/WMI -ClassName LENOVO_GAMEZONE_DATA
                    Invoke-CimMethod -InputObject $g -MethodName SetSmartFanMode -Arguments @{Data=255} | Out-Null
                    $o = Get-CimInstance -Namespace root/WMI -ClassName LENOVO_OTHER_METHOD
                    foreach ($id in 0x0102FF00, 0x0101FF00, 0x0103FF00) { Invoke-CimMethod -InputObject $o -MethodName SetFeatureValue -Arguments @{IDs=$id; value={{watts}}} | Out-Null }
                    """;
                return RunTool("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script]);
            case "ryzenadj":
                if (RyzenAdj.FindWindows() is not { } exe) return "ryzenadj.exe isn't installed";
                return RunTool(exe, RyzenAdj.Args(watts));
            default: return "bad command";
        }
    }

    /// <summary>The MSI Claw's last button since it was asked (41 the Claw button, 88 quick settings; 0 none).</summary>
    public static async Task<int> ClawButtonAsync() => await SendAsync("claw-button 1") is { } r && r.StartsWith("claw ", StringComparison.Ordinal) && int.TryParse(r[5..], out int n) ? n : 0;

    private static System.Collections.Concurrent.ConcurrentQueue<int>? _clawEvents;

    /// <summary>The helper: listens for the Claw's events (a fixed PowerShell script; it ends with the helper).</summary>
    private static string ClawButton()
    {
        if (_clawEvents is null)
        {
            var events = _clawEvents = new();
            const string script = "$w = New-Object System.Management.ManagementEventWatcher 'root\\WMI', 'SELECT * FROM MSI_Event'; while ($true) { $e = $w.WaitForNextEvent(); [Console]::Out.WriteLine(([int]$e.MSIEvt) -band 255); [Console]::Out.Flush() }";
            var psi = new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script]) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            var p = Process.Start(psi);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { p?.Kill(true); } catch { } };
            if (p is not null) new Thread(() => { while (p.StandardOutput.ReadLine() is { } l) if (int.TryParse(l, out int n)) events.Enqueue(n); }) { IsBackground = true }.Start();
        }
        return "claw " + (_clawEvents.TryDequeue(out int code) ? code : 0);
    }

    /// <summary>A program's frame rate (<see cref="FrameCounter"/>); null: not known.</summary>
    public static async Task<int?> FramesAsync(int pid) =>
        Running && await SendAsync("fps " + pid) is { } r && r.StartsWith("fps ", StringComparison.Ordinal) && int.TryParse(r[4..], out int n) && n > 0 ? n : null;

    private static string? RunTool(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi);
        if (p is null) return "couldn't start " + Path.GetFileName(file);
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(15_000)) { try { p.Kill(true); } catch { } return Path.GetFileName(file) + " timed out"; }
        return p.ExitCode == 0 ? null : (err.Result + output.Result).Trim() is { Length: > 0 } msg ? msg : $"{Path.GetFileName(file)} failed ({p.ExitCode})";
    }
}
