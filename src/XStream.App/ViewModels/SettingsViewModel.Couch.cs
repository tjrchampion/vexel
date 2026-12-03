using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Config;

namespace XStream.App.ViewModels;

/// <summary>Settings › Launcher: couch mode, and adding Vexel to Steam's library.</summary>
public sealed partial class SettingsViewModel
{
    // ---- Appearance: the theme's colour and background (applied straight away) ----

    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> ThemeAccents { get; } = [];
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> ThemeBackgrounds { get; } = [];
    private string _accent = "green", _background = "dark";
    public string ThemeAccentName => Theme.AccentFor(_accent).Name;

    [RelayCommand]
    private void SetThemeAccent(string? key)
    {
        if (key is null) return;
        _accent = key;
        Theme.Apply(_accent, _background);
        Save(s => s with { ThemeAccent = key });
        SyncTheme();
    }

    [RelayCommand]
    private void SetThemeBackground(string? key)
    {
        if (key is null) return;
        _background = key;
        Theme.Apply(_accent, _background);
        Save(s => s with { ThemeBackground = key });
        SyncTheme();
    }

    /// <summary>Couch mode's background: the focused game's art, or a moving one.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> CouchBackgrounds { get; } = [];
    private string _couchBackground = "art";

    [RelayCommand]
    private void SetCouchBackground(string? key)
    {
        if (key is null) return;
        _couchBackground = key;
        Theme.SetCouchBackground(key);
        Save(s => s with { CouchBackground = key });
        SyncTheme();
    }

    /// <summary>Small, medium or large text (with everything round it).</summary>
    public System.Collections.ObjectModel.ObservableCollection<ChoiceItem> UiSizes { get; } = [];
    private string _uiSize = "medium";

    [RelayCommand]
    private void SetUiSize(string? key)
    {
        if (key is null) return;
        _uiSize = key;
        Services.UiSize.Set(key);
        Save(s => s with { UiSize = key });
        SyncTheme();
    }

    private void SyncTheme()
    {
        UiSizes.Clear();
        foreach (var c in Services.UiSize.Choices) UiSizes.Add(new ChoiceItem(c.Name, c.Key, c.Key == _uiSize));
        CouchBackgrounds.Clear();
        CouchBackgrounds.Add(new ChoiceItem("Game art", "art", _couchBackground == "art"));
        foreach (var (key, name) in XStream.App.Controls.AnimatedBackdrop.Kinds) CouchBackgrounds.Add(new ChoiceItem(name, key, _couchBackground == key));
        ThemeAccents.Clear();
        foreach (var a in Theme.Accents) ThemeAccents.Add(new ChoiceItem(a.Name, a.Key, a.Key == _accent, new Avalonia.Media.SolidColorBrush(a.Color)));
        ThemeBackgrounds.Clear();
        foreach (var b in Theme.Backgrounds)
            ThemeBackgrounds.Add(new ChoiceItem(b.Name, b.Key, b.Key == _background, new Avalonia.Media.SolidColorBrush(b.Surface2), new Avalonia.Media.SolidColorBrush(b.Text)));
        OnPropertyChanged(nameof(ThemeAccentName));
    }

    /// <summary>The Vexel logo animation and sound when Vexel opens.</summary>
    /// <summary>Navigation sounds, and how loud.</summary>
    [ObservableProperty] public partial bool UiSounds { get; set; }
    partial void OnUiSoundsChanged(bool value) => Save(s => s with { UiSounds = value });
    [ObservableProperty] public partial double UiSoundVolume { get; set; }
    partial void OnUiSoundVolumeChanged(double value) => Save(s => s with { UiSoundVolume = value });

    [ObservableProperty] public partial bool BootIntro { get; set; }
    partial void OnBootIntroChanged(bool value) => Save(s => s with { BootIntro = value });

    /// <summary>A ROG Ally's Armoury Crate / Command Center buttons open Vexel's quick menu (off: they work as usual).</summary>
    [ObservableProperty] public partial bool HandheldButtonMenu { get; set; }
    partial void OnHandheldButtonMenuChanged(bool value) => Save(s => s with { HandheldButtonMenu = value });
    /// <summary>Outside Vexel, the Xbox button is the system's (Game Bar on Windows) rather than Vexel's menu.</summary>
    [ObservableProperty] public partial bool OutsideSystemButton { get; set; }
    partial void OnOutsideSystemButtonChanged(bool value) => Save(s => s with { OutsideButton = value ? "system" : "vexel" });
    public string OutsideButtonTitle => OperatingSystem.IsWindows() ? "Outside Vexel, the Xbox button opens Game Bar" : "Outside Vexel, leave the Xbox button to the system";
    public string OutsideButtonDetail => "Off: it opens Vexel's menu, whatever app or game is in front."
        + (OperatingSystem.IsWindows() ? " Vexel switches Windows' own Game Bar setting as needed, so both never open, and puts it back when it closes." : "")
        + " In Vexel and its streams it's always Vexel's, and both sticks pressed in open Vexel's menu either way."
        + (HasHandheldButton ? " The handheld's own button follows this too." : "");
    /// <summary>Quick settings over a game leaves the game in front (off: the menu takes it while open).</summary>
    [ObservableProperty] public partial bool OverlayKeepsGameInFront { get; set; }
    partial void OnOverlayKeepsGameInFrontChanged(bool value) => Save(s => s with { OverlayKeepsGameInFront = value });
    public bool CanOverlay => XStream.App.Views.OverlayWindow.Supported;

    private static XStream.Core.Handheld.HandheldMaker? Maker => XStream.Core.Handheld.HandheldDevice.Current?.Maker;
    public string HandheldButtonTitle => Maker switch
    {
        XStream.Core.Handheld.HandheldMaker.Lenovo => "Legion buttons open Vexel's menu",
        XStream.Core.Handheld.HandheldMaker.Msi => "Claw buttons open Vexel's menu",
        _ => "Armoury Crate button opens Vexel's menu",
    };
    public string HandheldButtonDetail => Maker switch
    {
        XStream.Core.Handheld.HandheldMaker.Lenovo => "A press of either Legion button opens Vexel's quick settings instead, and Vexel sends Legion Space away if it opens too. A hold is left alone. Off: they work as usual.",
        XStream.Core.Handheld.HandheldMaker.Msi => "A press of the Claw or quick settings button opens Vexel's quick settings too. Windows only lets administrators hear these buttons, so it asks for permission each time Vexel starts while this is on. Off: they work as usual.",
        _ => "A press of the Armoury Crate or Command Center button opens Vexel's quick settings instead, and Vexel sends Armoury Crate away if it opens too. Holding Armoury Crate still brings up the app switcher. Off: they work as usual.",
    };
    public bool HasHandheldButton => XStream.Core.Handheld.HandheldButtons.Supported(XStream.Core.Handheld.HandheldDevice.Current);

    /// <summary>Windows with Xbox's full screen experience (handhelds): its home app opens first unless it's set to None.</summary>
    public bool ShowXboxHomeHint => OperatingSystem.IsWindows() && XStream.Core.Handheld.HandheldDevice.Current is not null;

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
        StartupStatus = XStream.Core.Native.StartupApp.SetEnabled(value) ?? (value ? "Vexel starts when you sign in." : "");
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
        BootIntro = s.BootIntro;
        UiSounds = s.UiSounds;
        UiSoundVolume = s.UiSoundVolume;
        _uiSize = s.UiSize;
        _accent = s.ThemeAccent;
        _background = s.ThemeBackground;
        _couchBackground = s.CouchBackground;
        SyncTheme();
        HandheldButtonMenu = s.HandheldButtonMenu;
        OutsideSystemButton = s.OutsideButton == "system";
        OverlayKeepsGameInFront = s.OverlayKeepsGameInFront;
        StoreApiKey = s.StoreApiKey;
        PartyServer = s.PartyServer;
        FindArtOnline = s.FindArtOnline;
        FindEmulation = s.FindEmulation;
        SyncRoms(s);
        BuyInStoreApp = s.BuyInStoreApp;
    }

    [ObservableProperty] public partial bool BuyInStoreApp { get; set; }
    partial void OnBuyInStoreAppChanged(bool value) => Save(s => s with { BuyInStoreApp = value });
    [ObservableProperty] public partial bool FindArtOnline { get; set; }
    partial void OnFindArtOnlineChanged(bool value) => Save(s => s with { FindArtOnline = value });

    // ---- Emulators ----
    public Home.LocalHomeSource? Local { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<string> RomFolders { get; } = [];
    [ObservableProperty] public partial bool FindEmulation { get; set; }
    partial void OnFindEmulationChanged(bool value) { Save(s => s with { FindEmulation = value }); if (!_loading) Local?.RescanRoms(); }
    [ObservableProperty] public partial string EmulatorsFound { get; set; } = "";

    private void SyncRoms(XStream.Core.Config.AppSettings s)
    {
        if (!RomFolders.SequenceEqual(s.RomFolders ?? [])) { RomFolders.Clear(); foreach (var f in s.RomFolders ?? []) RomFolders.Add(f); }
    }

    /// <summary>The section is being looked at: what's installed.</summary>
    private async void FindEmulators()
    {
        var names = await Task.Run(() => new XStream.Core.Local.Emulators().Names);
        EmulatorsFound = names.Count == 0 ? "No emulators found on this computer." : "Found: " + string.Join(", ", names) + ".";
    }

    [RelayCommand]
    private async Task AddRomFolder()
    {
        if (Platform.MainWindow?.StorageProvider is not { } sp) return;
        var picked = await sp.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "A folder of games for emulators" });
        if (picked.Count == 0 || Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]) is not { } path || RomFolders.Contains(path)) return;
        RomFolders.Add(path);
        Save(s => s with { RomFolders = [.. RomFolders] });
        Local?.RescanRoms();
    }

    [RelayCommand]
    private void RemoveRomFolder(string? path)
    {
        if (path is null || !RomFolders.Remove(path)) return;
        Save(s => s with { RomFolders = [.. RomFolders] });
        Local?.RescanRoms();
    }

    // ---- Optional services, with your own keys (kept in the system's secret store) ----
    public string SteamGridDbKey { get => ServiceKeys.Get(ServiceKeys.SteamGridDb); set => ServiceKeys.Set(ServiceKeys.SteamGridDb, value); }
    public string RetroUser { get => ServiceKeys.Get(ServiceKeys.RetroUser); set => ServiceKeys.Set(ServiceKeys.RetroUser, value); }
    public string RetroKey { get => ServiceKeys.Get(ServiceKeys.RetroKey); set => ServiceKeys.Set(ServiceKeys.RetroKey, value); }
    public string IgdbId { get => ServiceKeys.Get(ServiceKeys.IgdbId); set => ServiceKeys.Set(ServiceKeys.IgdbId, value); }
    public string IgdbSecret { get => ServiceKeys.Get(ServiceKeys.IgdbSecret); set => ServiceKeys.Set(ServiceKeys.IgdbSecret, value); }

    [ObservableProperty] public partial string PartyServer { get; set; } = "";
    partial void OnPartyServerChanged(string value) => Save(s => s with { PartyServer = value.Trim() });

    // ---- Store ----

    /// <summary>Your own IsThereAnyDeal key (empty: the built-in one).</summary>
    [ObservableProperty] public partial string StoreApiKey { get; set; } = "";
    partial void OnStoreApiKeyChanged(string value) { Save(s => s with { StoreApiKey = value.Trim() }); if (!_loading) StoreKeyChanged?.Invoke(); }
    public event Action? StoreKeyChanged;
}
