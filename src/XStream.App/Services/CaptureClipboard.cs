using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;

namespace XStream.App.Services;

/// <summary>
/// Copying captures for pasting elsewhere: a screenshot as a picture (paste into a chat or an editor), a clip as
/// the file itself (paste into a folder, or a chat app that takes files). On macOS through AppleScript (reliable for
/// both); elsewhere Avalonia's clipboard, falling back to the system's own tool (PowerShell, wl-copy or xclip).
/// </summary>
public static class CaptureClipboard
{
    /// <summary>Puts the picture at <paramref name="path"/> (PNG or JPEG) on the clipboard. False if that didn't work.</summary>
    public static async Task<bool> CopyImageAsync(string path)
    {
        if (OperatingSystem.IsMacOS())
        {
            string kind = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" ? "JPEG picture" : "«class PNGf»";
            return await RunAsync("osascript", ["-e", $"set the clipboard to (read (POSIX file \"{AppleScript(path)}\") as {kind})"]);
        }
        try
        {
            using var s = File.OpenRead(path);
            var item = new DataTransferItem();
            item.SetBitmap(new Avalonia.Media.Imaging.Bitmap(s));
            if (await SetAsync(item)) return true;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or NotImplementedException or InvalidOperationException) { }
        // The system's own tools, if Avalonia's clipboard couldn't take the picture.
        if (OperatingSystem.IsWindows())
            return await RunAsync("powershell.exe", ["-NoProfile", "-STA", "-Command",
                "Add-Type -AssemblyName System.Windows.Forms,System.Drawing; " +
                $"$i = [System.Drawing.Image]::FromFile('{path.Replace("'", "''")}'); [System.Windows.Forms.Clipboard]::SetImage($i); $i.Dispose()"]);
        string type = Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png";
        return Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 }
            ? await RunAsync("sh", ["-c", "wl-copy --type \"$1\" < \"$2\"", "sh", type, path])
            : await RunAsync("xclip", ["-selection", "clipboard", "-t", type, "-i", path]);
    }

    /// <summary>Puts the file itself on the clipboard (paste it into a folder or a chat). False if that didn't work.</summary>
    public static async Task<bool> CopyFileAsync(string path)
    {
        if (OperatingSystem.IsMacOS())
            return await RunAsync("osascript", ["-e", $"set the clipboard to (POSIX file \"{AppleScript(path)}\")"]);
        try
        {
            if (Platform.MainWindow is not { } w || TopLevel.GetTopLevel(w)?.StorageProvider is not { } sp
                || await sp.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(path))) is not { } file) return false;
            var item = new DataTransferItem();
            item.SetFile(file);
            return await SetAsync(item);
        }
        catch (Exception e) when (e is NotSupportedException or NotImplementedException or InvalidOperationException or UriFormatException) { return false; }
    }

    private static async Task<bool> SetAsync(DataTransferItem item)
    {
        if (Platform.MainWindow is not { } w || TopLevel.GetTopLevel(w)?.Clipboard is not { } cb) return false;
        var data = new DataTransfer();
        data.Add(item);
        await cb.SetDataAsync(data);
        return true;
    }

    private static string AppleScript(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static async Task<bool> RunAsync(string exe, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException) { return false; }
    }
}
