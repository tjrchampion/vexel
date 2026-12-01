using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Config;

namespace XStream.App.ViewModels;

/// <summary>Settings › Launcher: couch mode, and adding Vexel to Steam's library.</summary>
public sealed partial class SettingsViewModel
{
    /// <summary>Couch mode: the full-screen, controller-first layout (switches straight away).</summary>
    [ObservableProperty] public partial bool CouchMode { get; set; }
    partial void OnCouchModeChanged(bool value) => Save(s => s with { CouchMode = value });

    /// <summary>Open in couch mode from Steam's Big Picture or a Steam Deck's Game Mode.</summary>
    [ObservableProperty] public partial bool CouchModeFromSteam { get; set; }
    partial void OnCouchModeFromSteamChanged(bool value) => Save(s => s with { CouchModeFromSteam = value });

    /// <summary>What happened after "Add Vexel to Steam" ("Added to Steam. Restart Steam to see it.").</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSteamStatus))] public partial string SteamStatus { get; set; } = "";
    public bool HasSteamStatus => SteamStatus.Length > 0;

    [RelayCommand]
    private async Task AddToSteamAsync()
    {
        SteamStatus = "Adding to Steam…";
        SteamStatus = await SteamLibrary.AddVexelAsync();
    }

    /// <summary>Start Vexel in couch mode with the computer (the system's own record: Run key, LaunchAgent, autostart).</summary>
    [ObservableProperty] public partial bool StartWithComputer { get; set; }
    partial void OnStartWithComputerChanged(bool value)
    {
        if (_loadingStartup || value == XStream.Core.Native.StartupApp.IsEnabled) return;
        StartupStatus = XStream.Core.Native.StartupApp.SetEnabled(value) ?? (value ? "Vexel starts in couch mode when you sign in." : "");
    }
    public bool CanStartWithComputer => XStream.Core.Native.StartupApp.Supported;
    public bool IsDeckGameMode => !XStream.Core.Native.StartupApp.Supported;

    /// <summary>Windows: Vexel instead of the desktop (this user only; from the next sign-in).</summary>
    [ObservableProperty] public partial bool ReplaceDesktop { get; set; }
    partial void OnReplaceDesktopChanged(bool value)
    {
        if (_loadingStartup || value == XStream.Core.Native.StartupApp.IsShell) return;
        StartupStatus = XStream.Core.Native.StartupApp.SetShell(value)
            ?? (value ? "From your next sign-in, Vexel is what Windows starts. Its menu opens the desktop when you need it."
                      : "From your next sign-in, Windows starts its desktop again.");
        _loadingStartup = true;
        StartWithComputer = XStream.Core.Native.StartupApp.IsEnabled;
        _loadingStartup = false;
    }
    public bool CanReplaceDesktop => OperatingSystem.IsWindows();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStartupStatus))] public partial string StartupStatus { get; set; } = "";
    public bool HasStartupStatus => StartupStatus.Length > 0;
    private bool _loadingStartup;

    private void LoadCouch(AppSettings s)
    {
        _loadingStartup = true;
        StartWithComputer = XStream.Core.Native.StartupApp.IsEnabled;
        ReplaceDesktop = XStream.Core.Native.StartupApp.IsShell;
        _loadingStartup = false;
        CouchMode = s.CouchMode;
        CouchModeFromSteam = s.CouchModeFromSteam;
    }
}
