using System.Runtime.Versioning;
using Microsoft.Win32;

namespace XStream.App.Services;

/// <summary>
/// Installed with Vexel-Setup.exe (installer/vexel.iss): Vexel then updates itself in place, which the installer
/// never hears about, so its entry in Settings > Apps would keep showing the version first installed. Each launch
/// puts the running version there instead.
/// </summary>
internal static class InstallInfo
{
    // The installer's AppId (installer/vexel.iss) plus Inno Setup's "_is1".
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{109C2AD1-EFAE-42F0-8246-F78229FFD106}_is1";

    public static void Refresh()
    {
        if (OperatingSystem.IsWindows()) RefreshWindows();
    }

    [SupportedOSPlatform("windows")]
    private static void RefreshWindows()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
            if (key?.GetValue("InstallLocation") is not string dir || Environment.ProcessPath is not { } exe) return;
            // Only the installed copy speaks for the installation (not a Vexel.exe run from Downloads).
            if (!string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase)) return;
            string version = Updater.Current.ToString(3);
            if (key.GetValue("DisplayVersion") as string != version) key.SetValue("DisplayVersion", version);
        }
        catch { /* cosmetic only */ }
    }
}
