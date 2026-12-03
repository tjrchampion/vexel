using XStream.Player;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;

namespace XStream.App.ViewModels;

public sealed partial class NavItem(string title, string icon, ObservableObject page) : ObservableObject
{
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public ObservableObject Page { get; } = page;
    /// <summary>A small count beside the title (Play together: players while sharing); empty for none.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBadge))] public partial string Badge { get; set; } = "";
    public bool HasBadge => Badge.Length > 0;
}

/// <summary>
/// The shell: sidebar navigation, the shared stream state, and accounts. There's no sign-in wall: Vexel opens on Home
/// whether or not a Microsoft account is connected (PCs and PlayStations need none); the Xbox parts show a "Connect
/// your Xbox account" card instead, and the Accounts page (the sidebar's account card) connects everything.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly XboxService _xbox;

    private readonly GameArtService _art;

    public MainViewModel(XboxService xbox, SettingsStore settings, StreamLauncher launcher)
    {
        _xbox = xbox;
        _art = new GameArtService(xbox);
        Updates = new Updater(settings);
        Updates.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            UpdateText = Updates.Ready is { } r && Updater.CanSelfUpdate ? $"Vexel {r.Version} is ready" : "";
            SettingsPage.UpdateStatus = Updates.Status;
            SettingsPage.CanInstallUpdate = Updates.CanInstall;
            SettingsPage.UpdateAvailableElsewhere = Updates.Ready is not null && !Updater.CanSelfUpdate;
        });
        Settings = settings;
        Stream = new StreamViewModel(launcher);
        PhoneSignIn = new PhoneSignInViewModel();
        AccountsService = new AccountsService(xbox, settings);
        Accounts = new AccountsViewModel(AccountsService, settings, PhoneSignIn.ConnectAsync, OpenDevicesSection,
            () => PlayStation!.Setup.Consoles.Count(c => c.IsPaired));
        Consoles = new ConsolesViewModel(xbox, settings, Stream, _art);
        Cloud = new CloudViewModel(xbox, settings, Stream);
        Consoles.UseCloud(Cloud); // one library: cloud games on the Consoles page, installed games marked on the Cloud page
        Friends = new FriendsViewModel(xbox, settings);
        Together = new TogetherViewModel(settings, Stream, xbox);
        Pc = new PcServices(Stream); // gaming PCs (Sunshine): setup for Devices, games for Home
        PlayStation = new PlayStationViewModel(Stream); // its Home source and its Devices section (see PlayStationViewModel)
        Stream.ProfileProvider = () => settings.Current.Profile;
        Stream.CurrentSettings = () => settings.Current;
        Stream.SaveSettings = change => settings.Update(change);
        Party = new PartyViewModel(settings, Stream, Consoles.Say);
        Friends.Party = Party;
        string? gamertag = null;
        Party.Gamertag = () => IsSignedIn ? gamertag : null;
        Friends.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(FriendsViewModel.Tab) || !IsSignedIn || _demoSignedIn || gamertag is not null) return;
            try { gamertag = await xbox.GamertagAsync(); Party.GamertagKnown(); } catch { /* not now */ }
        };
        Sessions = new SessionsViewModel { Check = Consoles.Check, RunTest = Consoles.TestLastAsync };
        SettingsPage = new SettingsViewModel(settings) { Stream = Stream, MicButton = Party.MicButton };
        SettingsPage.Updates = Updates;
        SettingsPage.InstallUpdateRequested += RestartToUpdate;
        SettingsPage.OpenMappingRequested += () => SelectedNav = Nav.First(n => n.Page == Mapping);
        SettingsPage.Accounts = Accounts;
        SettingsPage.AccountsRequested += () => OpenAccountsCommand.Execute(null);
        Consoles.EditControlsRequested += (key, name) =>
        {
            Mapping.SelectKey(key, name);
            SelectedNav = Nav.First(n => n.Page == Mapping);
        };

        Mapping = new MappingViewModel(settings, _art)
        {
            CloudGames = () => Cloud.Recent.Select(g => ("cloud:" + g.Game.TitleId, g.Game.Name, (Func<Task<string?>>)(() => Cloud.Library.ArtAsync(g.Game, hero: true)))),
        };
        // Home: every game from every device, artwork first. Devices (the old Consoles page) is where they're set up.
        Home = new Home.HomeViewModel(Stream, Consoles);
        var xboxHome = new Home.XboxHomeSource(Consoles);
        var cloudHome = new Home.CloudHomeSource(Cloud);
        // Games installed on this computer (Steam, Epic, GOG, Heroic, the system's apps): played here, not streamed.
        var localHome = new Home.LocalHomeSource(Consoles.Say);
        LocalHome = localHome;
        Home.AddSource(localHome);
        AddApp = new AddAppViewModel(localHome) { Storage = () => Services.Platform.MainWindow?.StorageProvider };
        AddApp.AddFolder = async () => { AddApp.Close(); await SettingsPage.AddRomFolderCommand.ExecuteAsync(null); };
        AddApp.Controllers = () => Controllers > 0;
        Home.AddAppRequested += AddApp.Open;
        AddApp.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AddAppViewModel.IsOpen)) OnPropertyChanged(nameof(ShellEnabled)); };
        // Quick settings (brightness, power limit, per-game profiles): watches the installed games Home found.
        Power = new Services.PowerService(() => localHome.RomPlaying is { InstallDir: not null } rom ? [.. localHome.Found, .. localHome.AddedGames, rom] : [.. localHome.Found, .. localHome.AddedGames], () => localHome.AddedApps.Where(a => !a.AddedGame).ToList());
        Remap = new Services.RemapService(settings, Power, Consoles.Say);
        localHome.BeforePlay = Remap.BeforePlayAsync;
        Mapping.LocalGames = () => localHome.Found.Concat(localHome.AddedGames).Select(g => (Services.RemapService.Key(g.Id), g.Title, g.ArtPath ?? g.HeroPath));
        QuickMenu = new QuickMenuViewModel(Power, settings)
        {
            Pad = new PadChangesViewModel(settings)
            {
                Game = () => Power.Active?.Local is { } l ? (Services.RemapService.Key(l.Game.Id), l.Game.Title)
                    : Stream.IsStreaming && Stream.ServerId.StartsWith(PlayerHost.CloudPrefix, StringComparison.Ordinal) ? ("cloud:" + Stream.ServerId[PlayerHost.CloudPrefix.Length..], Stream.StartingGame)
                    : Stream.IsStreaming && !Stream.ServerId.Contains(':') && Mapping.Playing is { } now ? now : ("", ""),
                Unavailable = Services.RemapService.Problem,
                Plain = Remap.Plain,
            },
        };
        QuickMenu.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(QuickMenuViewModel.IsOpen)) Remap.Paused = QuickMenu.IsOpen; };
        QuickMenu.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(QuickMenuViewModel.IsOpen)) OnPropertyChanged(nameof(ShellEnabled)); };
        Home.AddSource(xboxHome);
        Home.AddSource(cloudHome);
        Home.AddSource(Pc.Home);
        Home.AddSource(PlayStation.Home);
        // Before an Xbox account is connected (and with none of your own Xbox or cloud games to show): games from the
        // public cloud catalogue, so Home isn't empty. Xbox and cloud games ask you to sign in when you press Play.
        _preview = new Home.PreviewCloudHomeSource(xbox, Cloud.Library,
            () => !IsSignedIn && xboxHome.Games.Count == 0 && cloudHome.Games.Count == 0, () => settings.Current.Locale);
        Home.AddSource(_preview);
        _preview.LoadingChanged += loading => Home.LoadingGames = loading;
        xboxHome.Changed += _preview.Update;
        cloudHome.Changed += _preview.Update;
        Home.Catalogue = cloudHome.All;
        Home.Installed = () => [.. localHome.Found, .. localHome.AddedGames, .. localHome.Roms];
        localHome.RomFolders = () => (settings.Current.RomFolders ?? [], settings.Current.FindEmulation);
        SettingsPage.Local = localHome;
        Home.Owned = () => localHome.Owned;
        localHome.ArtOnline = () => settings.Current.FindArtOnline;
        ArtPicker = new ArtPickerViewModel(Home.Shelf, localHome.Art) { Storage = () => Services.Platform.MainWindow?.StorageProvider };
        Cloud.LibraryChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(Home.Refresh);
        PlayTimes = new XStream.Core.Local.PlayTimes(Path.Combine(XStream.Core.Config.AppPaths.Root, "play-times.json"));
        Library = new LibraryViewModel(Home, settings, title => (Home.InstalledFor(title) is { } here ? here.Playtime ?? TimeSpan.Zero : localHome.OwnedTime(title)) + PlayTimes.For(title));
        Igdb = new XStream.Core.Local.Igdb(() => (Services.ServiceKeys.Get(Services.ServiceKeys.IgdbId), Services.ServiceKeys.Get(Services.ServiceKeys.IgdbSecret)), Path.Combine(XStream.Core.Config.AppPaths.Root, "time-to-beat.json"));
        Pick = new PickViewModel(Home, title => (Home.InstalledFor(title) is { } here ? here.Playtime ?? TimeSpan.Zero : localHome.OwnedTime(title)) + PlayTimes.For(title), Igdb);
        Downloads = new DownloadsViewModel(localHome, Home);
        Game = new GameDetailViewModel(Home, PlayTimes, () => IsSignedIn && !_demoSignedIn, xbox, settings);
        _playClock = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(30), Avalonia.Threading.DispatcherPriority.Background,
            (_, _) => PlayTimes.Tick(Power.Active is { } a && a.Local?.Game.Id.StartsWith("steam:", StringComparison.Ordinal) != true ? a.Title : null, DateTimeOffset.UtcNow));
        _playClock.Start();
        Game.Igdb = Igdb;
        Game.OwnedTime = localHome.OwnedTime;
        Game.OpenDownload = d => Downloads.OpenStoreCommand.Execute(d);
        Game.FindDownload = Downloads.Find;
        Downloads.Changed += Game.SyncDownload;
        Home.NeedsSignIn = t => (t.IsXbox || t.IsCloud) && !IsSignedIn;
        Home.ConfirmSwitch = next => SwitchPrompt.AskAsync(next, Stream.ConsoleName);
        Home.SignInRequested += () => { if (Accounts.Xbox.ConnectCommand.CanExecute(null)) Accounts.Xbox.ConnectCommand.Execute(null); };
        PlayStation.Home.SetupRequested += () => SelectedNav = Nav.First(n => n.Page == Consoles);
        Home.DevicesRequested += () => SelectedNav = Nav.First(n => n.Page == Consoles);
        Home.CloudRequested += () => Go("Library");
        Store = new StoreViewModel(settings, () => LocalHome.Found);
        Store.WatchPrices();
        SettingsPage.StoreKeyChanged += () => Store.KeyChanged();
        Nav =
        [
            new("Home", "Icon.Home", Home),
            new("Store", "Icon.Tag", Store),
            new("Library", "Icon.Grid", Library),
            new("Friends", "Icon.Friends", Friends),
            new("Clips", "Icon.Clips", Clips),
            new("Devices", "Icon.Devices", Consoles),
            new("Play together", "Icon.Together", Together),
            new("Mapping", "Icon.Gamepad", Mapping),
            new("Sessions", "Icon.History", Sessions),
            new("Settings", "Icon.Settings", SettingsPage),
        ];
        SelectedNav = Nav[0];
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CurrentPage) && CurrentPage == Consoles) { Pc.Setup.Opened(); PlayStation.Setup.Opened(); }
        };
        // Play together: the page from the Consoles page's stream header, Consoles from the page; the sidebar shows who's in.
        Stream.TogetherPageRequested += () => SelectedNav = Nav.First(n => n.Page == Together);
        Together.ConsolesRequested += () => SelectedNav = Nav.First(n => n.Page == Consoles);
        Stream.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(StreamViewModel.Together) or nameof(StreamViewModel.IsRunning))
                Nav.First(n => n.Page == Together).Badge = Stream.IsSharing ? Stream.Together!.Players.ToString() : "";
        };

        // Xbox messages: unread conversations and invites beside Friends; looked at in the background unless a stream is running.
        Friends.UnreadChanged += n => Nav.First(x => x.Page == Friends).Badge = n > 0 ? n.ToString() : "";
        Friends.StartMessagePolling(() => !IsSignedIn || Stream.IsRunning);
        Stream.RunningChanged += running => { if (!running) Friends.PokeMessages(); };
        Stream.Art = _art.Items;
        _art.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!Stream.IsRunning) Stream.Art = _art.Items; });
        // The Microsoft account: connected, expired (Reconnect, nothing else signs out) or disconnected.
        xbox.Account.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(SyncXbox);
        xbox.Account.Disconnected += () => Avalonia.Threading.Dispatcher.UIThread.Post(ForgetXbox);
        Consoles.SignInExpired += SyncXbox;
        PhoneSignIn.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PhoneSignInViewModel.IsOpen)) OnPropertyChanged(nameof(ShellEnabled)); };
        Accounts.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AccountsViewModel.IsFirstRun)) OnPropertyChanged(nameof(ShellEnabled)); };
        SwitchPrompt.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SwitchPromptViewModel.IsOpen)) OnPropertyChanged(nameof(ShellEnabled)); };
        Stream.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StreamViewModel.ShowStartScreen)) OnPropertyChanged(nameof(ShellEnabled)); };
        Stream.RunningChanged += running => { if (!running) Sessions.Refresh(); };
        IsSignedIn = xbox.SignedIn;
        _preview.Update(); // signed out from the start: IsSignedIn never changes, so look once now
        Notifications = new NotificationsViewModel(this);
        QuickMenu.Party = Party;
        QuickMenu.Stream = Stream;
        QuickMenu.Notifications = Notifications;
        Couch = new CouchViewModel(this);
    }

    /// <summary>Couch mode: the full-screen, controller-first layout shown instead of the sidebar (see CouchView).</summary>
    public CouchViewModel Couch { get; }

    /// <summary>The first page: all your games, whichever device they're on.</summary>
    public Home.HomeViewModel Home { get; }

    public SettingsStore Settings { get; }
    public MappingViewModel Mapping { get; }
    public GameArtService Art => _art;
    public Updater Updates { get; }

    // "Vexel 1.2.0 is ready. Restart to update" banner.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUpdate))] public partial string UpdateText { get; set; } = "";
    [ObservableProperty] public partial bool UpdateDismissed { get; set; }
    public bool HasUpdate => UpdateText.Length > 0 && !UpdateDismissed;
    partial void OnUpdateDismissedChanged(bool value) => OnPropertyChanged(nameof(HasUpdate));
    public event Action? RestartRequested;

    // Controller status (from the launcher's controller polling; -1 = not known).
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ControllerKnown), nameof(HasController), nameof(ControllerText))]
    public partial int Controllers { get; set; } = -1;
    public bool ControllerKnown => Controllers >= 0;
    public bool HasController => Controllers > 0;
    public string ControllerText => Controllers switch
    {
        < 0 => "",
        0 => "No controller connected",
        1 => ControllerKind switch
        {
            XStream.Core.Input.PadKind.PlayStation => "PlayStation controller connected",
            XStream.Core.Input.PadKind.Switch => "Switch controller connected",
            _ => "Controller connected",
        },
        var n => $"{n} controllers connected",
    };

    /// <summary>The first controller's kind: PlayStation pads get their own button names in the hints.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ControllerText), nameof(ControllerHint))]
    public partial XStream.Core.Input.PadKind ControllerKind { get; set; }

    public string ControllerHint
    {
        get { var p = PadGlyphs.Current; return $"{p.LB} / {p.RB} switch page · {p.A} select · {p.B} back · {p.Menu} streams your console · Exit is below"; }
    }
    partial void OnControllerKindChanged(XStream.Core.Input.PadKind value) => PadGlyphs.Current.Kind = value;
    partial void OnControllersChanged(int value) => Stream.NoController = value == 0;

    [RelayCommand]
    private void RestartToUpdate()
    {
        if (Updating) return;
        UpdateDismissed = false;
        if (Stream.IsRunning) { UpdateNote = "End the stream first, then it can restart."; return; }
        RestartRequested?.Invoke();
    }
    [RelayCommand] private void DismissUpdate() { UpdateDismissed = true; Notifications.Put("update", UpdateText); }
    /// <summary>What the update's doing, or why it couldn't ("Installing…"), in its bar.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUpdateNote))] public partial string UpdateNote { get; set; } = "";
    public bool HasUpdateNote => UpdateNote.Length > 0;
    [ObservableProperty] public partial bool Updating { get; set; }
    public StreamViewModel Stream { get; }
    /// <summary>"Sign in with your phone": the QR code dialog every sign-in uses.</summary>
    public PhoneSignInViewModel PhoneSignIn { get; }
    public AccountsService AccountsService { get; }
    /// <summary>The Accounts page (from the sidebar's account card) and the first-run step.</summary>
    public AccountsViewModel Accounts { get; }
    public ConsolesViewModel Consoles { get; }
    public CloudViewModel Cloud { get; }
    public LibraryViewModel Library { get; }
    /// <summary>A game's page, over the shell.</summary>
    public GameDetailViewModel Game { get; }
    public XStream.Core.Local.Igdb Igdb { get; }
    /// <summary>"What should I play?".</summary>
    public PickViewModel Pick { get; }
    public DownloadsViewModel Downloads { get; }
    public XStream.Core.Local.PlayTimes PlayTimes { get; }
    private readonly Avalonia.Threading.DispatcherTimer _playClock;
    public FriendsViewModel Friends { get; }
    public TogetherViewModel Together { get; }
    /// <summary>Gaming PCs running Sunshine: <see cref="PcServices.Setup"/> (Devices) and <see cref="PcServices.Home"/> (Home's PC games).</summary>
    public PcServices Pc { get; }
    public PlayStationViewModel PlayStation { get; }
    public PartyViewModel Party { get; }
    public NotificationsViewModel Notifications { get; }
    public SessionsViewModel Sessions { get; }
    public ClipsViewModel Clips { get; } = new();
    public SettingsViewModel SettingsPage { get; }
    public StoreViewModel Store { get; }
    public ObservableCollection<NavItem> Nav { get; }

    /// <summary>
    /// The Microsoft account is connected and not expired, so the Xbox parts (consoles, cloud, friends) can load. Nothing
    /// is hidden behind it any more; it only decides what's fetched and where the connect card shows.
    /// </summary>
    [ObservableProperty] public partial bool IsSignedIn { get; set; }
    partial void OnIsSignedInChanged(bool value) { _preview?.Update(); Home?.SignInChanged(); }
    private readonly Home.PreviewCloudHomeSource? _preview;
    /// <summary>The sidebar item that's selected; none while the Accounts page (not in the list) is showing.</summary>
    [ObservableProperty] public partial NavItem? SelectedNav { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsAccountsPage))] public partial ObservableObject? CurrentPage { get; set; }
    /// <summary>The Accounts page is showing (the sidebar's account card is highlighted).</summary>
    public bool IsAccountsPage => CurrentPage == Accounts;
    /// <summary>The sidebar and pages take input (not while the connecting screen, a sign-in or the first-run step is over them).</summary>
    public bool ShellEnabled => !Stream.ShowStartScreen && !PhoneSignIn.IsOpen && !Accounts.IsFirstRun && !SwitchPrompt.IsOpen && AddApp is not { IsOpen: true } && QuickMenu is not { IsOpen: true } && !AskStartup;

    /// <summary>"End this stream and play …?": Play on another game while a stream is running (browsing).</summary>
    public SwitchPromptViewModel SwitchPrompt { get; } = new();
    public AddAppViewModel AddApp { get; }
    public ArtPickerViewModel ArtPicker { get; }
    public Services.PowerService Power { get; }
    public Home.LocalHomeSource LocalHome { get; }
    public Services.RemapService Remap { get; }
    [CommunityToolkit.Mvvm.Input.RelayCommand] private void OpenQuickMenu() => QuickMenu.Open();

    /// <summary>First run on a handheld: "Start Vexel with this handheld?" (asked once).</summary>
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] public partial bool AskStartup { get; set; }
    partial void OnAskStartupChanged(bool value) => OnPropertyChanged(nameof(ShellEnabled));
    public string StartupQuestion => $"Start Vexel with this {Core.Handheld.HandheldDevice.Current?.Name ?? "handheld"}?";

    /// <summary>Asks, if this is a handheld that hasn't been asked and Vexel doesn't start with it already.</summary>
    public void MaybeAskStartup()
    {
        if (Settings.Current.AskedStartup || Core.Handheld.HandheldDevice.Current is null || !Core.Native.StartupApp.Supported
            || Core.Native.StartupApp.IsEnabled || Core.Native.StartupApp.IsShell) return;
        AskStartup = true;
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void StartupYes()
    {
        AskStartup = false;
        Settings.Update(s => s with { AskedStartup = true });
        Consoles.Say(Core.Native.StartupApp.SetEnabled(true) ?? "Vexel will open when you sign in. Change it in Settings › Launcher.");
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void StartupNo()
    {
        AskStartup = false;
        Settings.Update(s => s with { AskedStartup = true });
    }
    public QuickMenuViewModel QuickMenu { get; }

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null) return; // the Accounts page: CurrentPage is set by OpenAccounts
        CurrentPage = value?.Page;
        if (value?.Page == Sessions) Sessions.Refresh();
        if (value?.Page == Store) Store.Opened();
        if (value?.Page == Mapping) Mapping.RefreshGames();
        if (value?.Page == Consoles && !Consoles.Loaded && IsSignedIn) _ = Consoles.RefreshAsync();
        // The cloud library: shown from the cache straight away, refreshed when the page is opened.
        if (value?.Page == Library) { Library.Opened(); if (IsSignedIn && !Cloud.Loaded && !Cloud.IsLoading) _ = Cloud.RefreshAsync(); }
        if (value?.Page == Friends && IsSignedIn) Friends.Opened();
        if (value?.Page == Together) Together.Opened();
        if (value?.Page == Clips) Clips.Opened();
    }

    /// <summary>Goes to a page by its name ("Devices").</summary>
    public void Go(string title) => SelectedNav = Nav.First(n => n.Title == title);

    [RelayCommand]
    private void OpenAccounts()
    {
        SelectedNav = null;
        CurrentPage = Accounts;
        Accounts.Opened();
    }

    /// <summary>Devices, scrolled to its PCs ("pc") or PlayStations ("ps") section (from the Accounts page).</summary>
    private void OpenDevicesSection(string section)
    {
        SelectedNav = Nav.First(n => n.Page == Consoles);
        Consoles.ShowSection(section);
    }

    /// <summary>The Microsoft account changed: load the Xbox parts when it connects, forget them when it's disconnected.
    /// Expired keeps what's on screen (with the Reconnect card) rather than signing the app out.</summary>
    private void SyncXbox()
    {
        if (_demoSignedIn) return;
        bool was = IsSignedIn;
        IsSignedIn = _xbox.SignedIn;
        Accounts.Notify();
        if (IsSignedIn && !was)
        {
            _ = Consoles.RefreshAsync();
            _ = _art.RefreshSoon(Settings.Current);
            if (CurrentPage == Library) _ = Cloud.RefreshAsync();
            if (CurrentPage == Friends) Friends.Opened();
        }
        // Not connected any more keeps the cached library, art and friends (only Disconnect clears them: see ForgetXbox).
        // A sign-in that can't be read (a new build, a locked keyring) must not wipe what Home shows.
    }

    public async Task StartupAsync()
    {
        Accounts.CountDevices();
        // Not over a demo's screenshot (XSTREAM_DEMO_ACCOUNTS=firstrun shows it on purpose).
        if (!Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal)))
            Accounts.MaybeShowFirstRun();
        _ = AccountsService.RefreshAllAsync(); // renews what it can quietly; an expired one says Reconnect
        if (!IsSignedIn) return;
        _ = _art.RefreshSoon(Settings.Current);
        await Consoles.RefreshAsync();
    }

    /// <summary>A command-line shortcut (see <see cref="LaunchArgs"/>): start that stream straight away.</summary>
    public async Task LaunchAsync(LaunchArgs a)
    {
        string? problem;
        if (a.CloudTitleId is { } title) problem = await Cloud.StreamTitleAsync(title);
        else problem = await Consoles.LaunchAsync(a);
        if (problem is not null) Consoles.Error = $"Shortcut: {problem}.";
    }

    /// <summary>LB / RB: the tab before or after (from a page in the menu: Home).</summary>
    public void SwitchPage(int delta)
    {
        if (QuickMenu.IsOpen) { QuickMenu.SwitchTab(delta); return; }
        if (!ShellEnabled || Couch.HasOverlay || Couch.StoreModal) return;
        int at = Couch.Tabs.ToList().FindIndex(t => t.IsOn);
        SelectedNav = at < 0 ? Nav[0] : Couch.Tabs[(at + delta + Couch.Tabs.Count) % Couch.Tabs.Count].Nav;
    }

    /// <summary>LT / RT: on Home the row above or below, in the Store the category before or after.</summary>
    public void Step(int delta)
    {
        if (!ShellEnabled || QuickMenu.IsOpen || Couch.HasOverlay || Couch.StoreModal) return;
        if (Couch.IsStoreTab) Store.NextCategory(delta); else if (Couch.IsLibraryTab) Library.NextFilter(delta); else if (Couch.IsHomeTab) Couch.JumpRow(delta);
    }

    /// <summary>B on the controller / Escape: cancel a sign-in, skip the first-run step, close the finished-stream panel, or go home.</summary>
    public void Back()
    {
        if (PhoneSignIn.IsOpen) { PhoneSignIn.Close(); return; }
        if (Accounts.IsFirstRun) { Accounts.FinishFirstRunCommand.Execute(null); return; }
        if (SwitchPrompt.IsOpen) { SwitchPrompt.Answer(false); return; }
        if (AskStartup) { StartupNo(); return; }
        if (QuickMenu is { IsOpen: true }) { if (!QuickMenu.Back()) QuickMenu.Close(); return; }
        if (AddApp is { IsOpen: true }) { AddApp.Close(); return; }
        if (Stream.IsAway && !Stream.IsBrowsing) { Stream.ReturnToGameCommand.Execute(null); return; } // Settings over the stream (browsing: B goes back as usual)
        if (Stream.ShowLoader) { Stream.StopCommand.Execute(null); return; }
        if (Stream.StartFailed && !Stream.IsRunning) { Stream.DismissCommand.Execute(null); return; }
        if (Couch.HasOverlay) { Couch.Back(); return; }
        if (Stream.HasResult && !Stream.IsRunning) { Stream.DismissCommand.Execute(null); return; }
        if (CurrentPage == Friends && Friends.Back()) return;
        if (CurrentPage == Clips && Clips.Back()) return;
        if (CurrentPage == Store && Store.Back()) return;
        if (SelectedNav != Nav[0]) { SelectedNav = Nav[0]; return; }
        Couch.Back(); // Home, full screen: "Quit Vexel?"
    }

    /// <summary>Close Vexel (ends a running stream cleanly first).</summary>
    public event Action? ExitRequested;

    [RelayCommand]
    private void Exit() => ExitRequested?.Invoke();

    /// <summary>Disconnected (Accounts › Disconnect): what was fetched with the account goes too.</summary>
    private void ForgetXbox()
    {
        _art.Forget();
        CloudLibrary.Forget();
        Friends.Forget();
        Notifications.ForgetXbox();
        Consoles.Consoles.Clear();
        Consoles.Loaded = false;
    }

    private bool _demoSignedIn;

    /// <summary>The XSTREAM_DEMO_* screenshots: show the Xbox parts as if an account were connected (nothing is fetched).</summary>
    public void DemoSignIn()
    {
        _demoSignedIn = true;
        IsSignedIn = true;
        if (Accounts.Xbox.Provider is not AccountsViewModel.DemoAccount)
            Accounts.Xbox.Provider = new AccountsViewModel.DemoAccount(_xbox.Account, XStream.Core.Accounts.AccountState.Connected, null);
        Accounts.Notify();
    }
}
