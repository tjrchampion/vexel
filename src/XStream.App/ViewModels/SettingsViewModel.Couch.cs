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

    private void LoadCouch(AppSettings s)
    {
        CouchMode = s.CouchMode;
        CouchModeFromSteam = s.CouchModeFromSteam;
    }
}
