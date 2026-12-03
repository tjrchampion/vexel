using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Native;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>One choice in couch mode's options or menu panel.</summary>
public sealed class CouchAction(string title, string icon, Action run)
{
    public string Title { get; } = title;
    public string Icon { get; } = icon;
    public IRelayCommand Command { get; } = new RelayCommand(run);
}

/// <summary>One line in the boost's details: what it is, how it stands, and one small action.</summary>
public sealed class BoostRow(string title, string detail, string action, Action run)
{
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public string Action { get; } = action;
    public IRelayCommand Command { get; } = new RelayCommand(run);
}

/// <summary>
/// Couch mode: the launcher as big rows for a TV, driven by a controller. The rows are the Home page's (every device:
/// jump back in, then each console, PC and PlayStation), the cloud library, your consoles and friends online; it holds
/// no logic of its own for streaming or the lists, so both layouts always agree. This adds only what's couch-only: on
/// or off, the spotlight on the focused item, search with an on-screen keyboard, the options and menu panels, and
/// "Exit couch mode?".
/// </summary>
/// <summary>One of the tabs across the top.</summary>
public sealed partial class CouchTab(NavItem nav) : ObservableObject
{
    public NavItem Nav { get; } = nav;
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>A titled group in the menu.</summary>
public sealed record CouchMenuGroup(string Title, IReadOnlyList<CouchAction> Items);

public sealed partial class CouchViewModel : ObservableObject
{
    private const int CloudRow = 24;
    private readonly MainViewModel _main;

    public CouchViewModel(MainViewModel main)
    {
        _main = main;
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsSignedIn)) { NotifyShown(); if (main.IsSignedIn && !InDemo) LoadRows(); } };
        main.Stream.PropertyChanged += OnStreamChanged;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.HasController)) OnPropertyChanged(nameof(HasController));
            if (e.PropertyName is nameof(MainViewModel.HasUpdate)) OnPropertyChanged(nameof(HasUpdate));
            if (e.PropertyName != nameof(MainViewModel.CurrentPage)) return;
            CloseOverlays();
            NotifyShown();
        };
        foreach (var n in main.Nav.Take(5)) Tabs.Add(new CouchTab(n));
        SyncTabs();
        Notifications.Chosen += CloseOverlays;
        Notifications.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(NotificationsViewModel.HasToast)) OnPropertyChanged(nameof(ShowToast)); };
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(HasOverlay)) OnPropertyChanged(nameof(ShowToast)); };
        Party.ShowParty += () => { CloseOverlays(); PartyOpen = true; };
        Home.Rebuilt += FillCloud;
        Home.ShowDetails = t => { CloseOverlays(); Game.Open(t); };
        Game.Close = CloseOverlays;
        HookShelf();
        Game.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(GameDetailViewModel.IsOpen)) { OnPropertyChanged(nameof(HasOverlay)); FocusRequested?.Invoke(); } };
        main.Cloud.Recent.CollectionChanged += OnCloudChanged;
        main.Cloud.Games.CollectionChanged += OnCloudChanged;
        main.Friends.Online.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFriends));
        main.Consoles.Games.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasGames));
        _clock = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(15), Avalonia.Threading.DispatcherPriority.Background, (_, _) => Tick());
        Tick();
    }

    public ConsolesViewModel Consoles => _main.Consoles;
    public Home.HomeViewModel Home => _main.Home;
    public CloudViewModel Cloud => _main.Cloud;
    public FriendsViewModel Friends => _main.Friends;
    public StreamViewModel Stream => _main.Stream;
    public StoreViewModel Store => _main.Store;

    public MainViewModel Main => _main;

    // ---- Where we are: the tabs across the top (LB / RB); everything else is a page opened from the menu ----

    public ObservableCollection<CouchTab> Tabs { get; } = [];
    public bool IsHomeTab => _main.CurrentPage == Home;
    public bool IsStoreTab => _main.CurrentPage == Store;
    /// <summary>One of the other pages (hosted under the top bar by MainWindow).</summary>
    public bool IsLibraryTab => _main.CurrentPage == _main.Library;
    public LibraryViewModel Library => _main.Library;
    public GameDetailViewModel Game => _main.Game;
    public bool IsPageTab => !IsHomeTab && !IsStoreTab && !IsLibraryTab;
    /// <summary>The store's panel or a game's prices are over it.</summary>
    public bool StoreModal => IsStoreTab && Store.Modal;
    public bool HasController => _main.HasController;
    public bool HasUpdate => _main.HasUpdate;
    /// <summary>The name of a page that isn't a tab ("Settings"), beside the tabs.</summary>
    public string PageTitle => IsPageTab && Tabs.All(t => !t.IsOn) ? _main.SelectedNav is { } n ? n.Page == _main.Mapping ? "Controls" : n.Title : "Accounts" : "";
    public bool HasPageTitle => PageTitle.Length > 0;

    [RelayCommand] private void SelectTab(CouchTab? tab) { if (tab is not null) _main.SelectedNav = tab.Nav; }

    private void SyncTabs() { foreach (var t in Tabs) t.IsOn = t.Nav.Page == _main.CurrentPage; }

    /// <summary>A store game picked from the search panel: its prices.</summary>
    [RelayCommand]
    private void OpenStoreGame(StoreGameViewModel? game)
    {
        if (game is null) return;
        CloseOverlays();
        Store.OpenCommand.Execute(game);
        FocusRequested?.Invoke();
    }

    /// <summary>The cloud row: recently played first, then the rest of the library (the first few dozen).</summary>
    public ObservableCollection<Home.HomeTileViewModel> CloudGames { get; } = [];
    public bool HasCloud => CloudGames.Count > 0;
    public bool HasFriends => Friends.Online.Count > 0;
    public bool HasGames => Consoles.Games.Count > 0;

    // ---- On and off ------------------------------------------------------------------------------------------

    /// <summary>How Vexel was started (Steam's Big Picture, with the computer…), or Off for an ordinary start.</summary>
    public CouchStart Reason { get; private set; }

    /// <summary>Home or the Store is on screen (the parts of the shell with rows and tiles).</summary>
    public bool ShowCouch => !IsPageTab;

    private void NotifyShown()
    {
        SyncTabs();
        foreach (var n in new[] { nameof(ShowCouch), nameof(IsHomeTab), nameof(IsStoreTab), nameof(IsLibraryTab), nameof(IsPageTab), nameof(PageTitle), nameof(HasPageTitle) }) OnPropertyChanged(n);
        FocusRequested?.Invoke();
    }

    private void OnStreamChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StreamViewModel.IsRunning)) { OnPropertyChanged(nameof(IsStreaming)); CloseOverlays(); }
    }

    /// <summary>A stream is running (connecting or live) while the couch is on screen: the "Back to game" bar.</summary>
    public bool IsStreaming => Stream.IsRunning;

    /// <summary>Vexel started (or was started again): everything up to date.</summary>
    public void Enter(CouchStart why)
    {
        Reason = why;
        CloseOverlays();
        Home.ShowEverything();
        _clock.Start();
        Tick();
        if (InDemo) { if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BOOST") == "1") StartBoost(); return; }
        _main.LocalHome.Refresh();
        if (_main.IsSignedIn) { bool fresh = !Consoles.Loaded; LoadRows(); if (!fresh) Refresh(); }
        _ = _main.Updates.CheckAsync();
        // The gaming boost closes background apps, so only by itself where Vexel is the console: a handheld, or started
        // from Big Picture, Game Mode or with the computer. Anywhere else it's in the menu.
        if (why != CouchStart.Off || XStream.Core.Handheld.HandheldDevice.Current is not null) StartBoost();
    }

    private static bool InDemo => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal));

    /// <summary>The rows come from the pages, which load when they're opened: open them, as it were.</summary>
    private void LoadRows()
    {
        if (!Consoles.Loaded && !Consoles.IsLoading) _ = Consoles.RefreshAsync();
        if (!Cloud.Loaded && !Cloud.IsLoading) _ = Cloud.RefreshAsync();
        Friends.Opened();
        _main.Pc.Setup.Opened();          // PCs and PlayStations: their games are rows too
        _main.PlayStation.Setup.Opened();
        FillCloud();
    }

    /// <summary>Y: fetch everything again.</summary>
    public void Refresh()
    {
        Consoles.RefreshCommand.Execute(null);
        if (!Cloud.IsLoading) _ = Cloud.RefreshAsync();
        Friends.RefreshCommand.Execute(null);
    }

    private void OnCloudChanged(object? sender, NotifyCollectionChangedEventArgs e) => FillCloud();

    private void FillCloud()
    {
        ViewModels.Home.HomeViewModel.Sync(CloudGames, Home.CloudOnly(CloudRow));
        OnPropertyChanged(nameof(HasCloud));
    }

    // ---- Back, menu, options ---------------------------------------------------------------------------------

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool AskingExit { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool MenuOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay), nameof(HasOptions))] public partial string OptionsTitle { get; set; } = "";
    public bool HasOptions => OptionsTitle.Length > 0;
    public bool HasOverlay => AskingExit || MenuOpen || HasOptions || SearchOpen || BoostOpen || NotificationsOpen || PartyOpen || PromptOpen || ArtPicker is { IsOpen: true } || Pick is { IsOpen: true } || Downloads is { IsOpen: true } || Game is { IsOpen: true };
    public ObservableCollection<CouchAction> Options { get; } = [];
    public IReadOnlyList<CouchMenuGroup> MenuGroups { get; private set; } = [];

    /// <summary>The controller should land somewhere new (a panel opened or closed, the layout switched).</summary>
    public event Action? FocusRequested;
    /// <summary>LB / RB: the view moves focus to the row above or below.</summary>
    public event Action<int>? RowJumpRequested;

    partial void OnAskingExitChanged(bool value) => FocusRequested?.Invoke();
    // ---- The bell and the party, full height from the right like the menu ----

    public NotificationsViewModel Notifications => _main.Notifications;
    public PartyViewModel Party => _main.Party;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool NotificationsOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool PartyOpen { get; set; }
    partial void OnNotificationsOpenChanged(bool value) { if (!value) Notifications.Seen(); else Notifications.Toast = null; FocusRequested?.Invoke(); }
    partial void OnPartyOpenChanged(bool value) => FocusRequested?.Invoke();

    /// <summary>A notification passing by (not over the panel that lists them, or the party's).</summary>
    public bool ShowToast => Notifications.HasToast && !NotificationsOpen && !PartyOpen && !MenuOpen;

    [RelayCommand]
    public void ToggleNotifications()
    {
        bool open = !NotificationsOpen;
        CloseOverlays();
        NotificationsOpen = open;
    }

    [RelayCommand]
    public void ToggleParty()
    {
        bool open = !PartyOpen;
        CloseOverlays();
        if (open && Party.IsOff) { _main.Go("Friends"); Friends.Tab = "Vexel"; return; } // where it's turned on
        PartyOpen = open;
    }

    partial void OnMenuOpenChanged(bool value) => FocusRequested?.Invoke();
    partial void OnOptionsTitleChanged(string value) => FocusRequested?.Invoke();

    /// <summary>B / Escape. True when couch mode used it: closes a panel, comes back from Settings, or asks to leave.</summary>
    public bool Back()
    {
        if (BoostOpen && BoostDetails) { BoostDetails = false; return true; } // B in Details: back to the summary
        if (HasOverlay) { CloseOverlays(); return true; }
        if (IsFullScreen?.Invoke() != true) return false; // in a window, its own close button quits
        AskingExit = true;
        return true;
    }

    /// <summary>Set by the app.</summary>
    public Func<bool>? IsFullScreen { get; set; }
    public Action? ToggleFullScreen { get; set; }

    [RelayCommand] private void Quit() { CloseOverlays(); _main.ExitCommand.Execute(null); }

    [RelayCommand]
    private void CloseOverlays()
    {
        Game.IsOpen = false;
        BoostOpen = false;
        AskingExit = false;
        SearchOpen = false;
        MenuOpen = false;
        NotificationsOpen = false;
        PartyOpen = false;
        PromptOpen = false;
        ArtPicker.IsOpen = false;
        Pick.IsOpen = false;
        Downloads.IsOpen = false;
        OptionsTitle = "";
        Options.Clear();
    }

    /// <summary>The Menu button: everything that isn't a tab, in three short groups.</summary>
    [RelayCommand]
    public void ToggleMenu()
    {
        if (MenuOpen) { MenuOpen = false; return; }
        CloseOverlays();
        CouchAction Page(string title, string icon, string? label = null) => new(label ?? title, icon, () => { CloseOverlays(); _main.Go(title); });
        CouchAction Do(string title, string icon, Action run) => new(title, icon, () => { CloseOverlays(); run(); });
        var vexel = new List<CouchAction>
        {
            Do("Quick settings", "Icon.Bolt", _main.QuickMenu.Open),
            Do("Gaming boost", "Icon.Speed", ShowBoost),
            Do("Refresh", "Icon.Refresh", Refresh),
        };
        if (XStream.Core.Native.StartupApp.RunningAsShell(Environment.GetCommandLineArgs()))
        {
            // Vexel is all there is (instead of the Windows desktop): the desktop and the power buttons live here.
            vexel.Add(Do("Windows desktop", "Icon.Pc", XStream.Core.Native.StartupApp.OpenDesktop));
            vexel.Add(Do("Sleep", "Icon.Moon", XStream.Core.Native.StartupApp.Sleep));
            vexel.Add(Do("Restart", "Icon.Refresh", () => { EndBoostNow(); XStream.Core.Native.StartupApp.Restart(); }));
            vexel.Add(Do("Shut down", "Icon.Power", () => { EndBoostNow(); XStream.Core.Native.StartupApp.ShutDown(); }));
        }
        else
        {
            vexel.Add(Do(IsFullScreen?.Invoke() == true ? "Use a window" : "Full screen", "Icon.Upscale", () => ToggleFullScreen?.Invoke()));
            vexel.Add(Do("Quit Vexel", "Icon.Power", () => _main.ExitCommand.Execute(null)));
        }
        MenuGroups =
        [
            new("Play", [Do("Pick a game", "Icon.Dice", Pick.Open), .. Downloads.Any ? [Do("Downloads", "Icon.Download", Downloads.Open)] : Array.Empty<CouchAction>(), Page("Devices", "Icon.Devices"), Page("Play together", "Icon.Together"), Do("Party", "Icon.Mic", ToggleParty), Do("Add a game or app", "Icon.Grid", _main.AddApp.Open), Page("Sessions", "Icon.History")]),
            new("Set up", [Page("Settings", "Icon.Settings"), Do("Accounts", "Icon.Account", () => _main.OpenAccountsCommand.Execute(null)), Page("Mapping", "Icon.Gamepad", "Controls")]),
            new("Vexel", vexel),
        ];
        OnPropertyChanged(nameof(MenuGroups));
        MenuOpen = true;
    }

    public void JumpRow(int delta) { if (ShowCouch && !HasOverlay) RowJumpRequested?.Invoke(delta); }

    /// <summary>X on a tile (or right-click): what else it can do.</summary>
    public void ShowOptions(object? item)
    {
        if (!ShowCouch || HasOverlay) return;
        var list = new List<CouchAction>();
        string title;
        switch (item)
        {
            case ConsoleItemViewModel c:
                title = c.Name;
                if (!Stream.IsRunning) list.Add(new("Stream", "Icon.Play", () => Run(Consoles.StartStreamCommand, c)));
                if (Consoles.HasConsoleChoice && Consoles.GamesConsole != c) list.Add(new("Show its games", "Icon.Grid", () => Run(Consoles.ShowGamesOnCommand, c)));
                if (c.ShowPower)
                {
                    list.Add(new("Turn off", "Icon.Power", () => Run(Consoles.TurnOffCommand, c)));
                    list.Add(new("Restart", "Icon.Refresh", () => Run(Consoles.RestartCommand, c)));
                }
                list.Add(new("Add to Steam", "Icon.OpenLink", () => Steam(SteamLibrary.AddConsoleAsync(c.Name))));
                break;
            case RecentGameViewModel g:
                title = g.Name;
                list.Add(new("Play", "Icon.Play", () => Run(g.PlayCommand, g)));
                if (Consoles.GamesConsole is { } on)
                    list.Add(new("Add to Steam", "Icon.OpenLink", () => Steam(SteamLibrary.AddGameAsync(on.Name, g.ProductId, g.Name, g.ArtPath))));
                break;
            case Home.HomeTileViewModel t:
                title = t.Title;
                list.Add(new("Play", "Icon.Play", () => Run(t.PlayCommand, t)));
                list.AddRange(ShelfActions(t));
                break;
            case CloudGameViewModel cg:
                title = cg.Name;
                list.Add(new("Play", "Icon.Play", () => Run(Cloud.StartStreamCommand, cg)));
                list.Add(new("Add to Steam", "Icon.OpenLink", async () => Steam(SteamLibrary.AddCloudAsync(cg.Game.TitleId, cg.Name, await Cloud.Library.ArtAsync(cg.Game, hero: true)))));
                break;
            default: return;
        }
        Options.Clear();
        foreach (var a in list) Options.Add(a);
        OptionsTitle = title;
    }

    private void Run(System.Windows.Input.ICommand cmd, object arg)
    {
        CloseOverlays();
        if (cmd.CanExecute(arg)) cmd.Execute(arg);
    }

    private async void Steam(Task<string> adding)
    {
        CloseOverlays();
        Consoles.Say("Adding to Steam…");
        Consoles.Say(await adding);
    }

    // ---- Spotlight: the focused item, large, across the top -------------------------------------------------------

    private object? _spotItem;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSpot))] public partial string SpotTitle { get; set; } = "";
    [ObservableProperty] public partial string SpotSource { get; set; } = "";
    [ObservableProperty] public partial string SpotIcon { get; set; } = "Icon.Gamepad";
    [ObservableProperty] public partial string SpotLine { get; set; } = "";
    [ObservableProperty] public partial string SpotAction { get; set; } = "";
    public bool HasSpot => SpotTitle.Length > 0;
    /// <summary>Past the first row: the spotlight shrinks to a strip (the view animates it) so whole rows fit below.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpotPlay))] public partial bool SpotCompact { get; set; }
    /// <summary>The big Play pill: on the first row (compact, A on the tile still plays).</summary>
    public bool ShowSpotPlay => HasSpotAction && !SpotCompact;
    public bool HasSpotAction => SpotAction.Length > 0;
    partial void OnSpotActionChanged(string value) { OnPropertyChanged(nameof(HasSpotAction)); OnPropertyChanged(nameof(ShowSpotPlay)); }

    /// <summary>The view calls this as focus moves: the spotlight shows that tile.</summary>
    public void Spot(object? item)
    {
        _spotItem = item;
        switch (item)
        {
            case Home.HomeTileViewModel t:
                SpotTitle = t.Title; SpotSource = t.SourceLabel; SpotIcon = t.SourceIcon;
                var played = t.Game.LastPlayed is { } at ? "Played " + Ago(at) : "";
                SpotLine = t.HasStatus && !t.Ready ? t.Status! : string.Join("  ·  ", new[] { t.IsCloud ? "" : t.DeviceName, t.IsLocal ? t.Game.Detail ?? "" : "", played }.Where(x => x.Length > 0));
                SpotAction = "Play";
                // An Xbox or cloud game with no Xbox account connected (the public preview, or an expired sign-in).
                if (Home.NeedsSignIn?.Invoke(t) == true) { SpotLine = "Connect your Xbox account to play"; SpotAction = "Sign in"; }
                break;
            case CloudGameViewModel c:
                SpotTitle = c.Name; SpotSource = "Xbox Cloud Gaming"; SpotIcon = "Icon.Cloud";
                SpotLine = c.Game.Publisher; SpotAction = "Play";
                break;
            case ConsoleItemViewModel c:
                SpotTitle = c.Name; SpotSource = c.TypeLabel; SpotIcon = "Icon.Console";
                SpotLine = c.GameName.Length > 0 ? $"{c.PowerLabel}  ·  {(c.IsPlayingNow ? "Playing" : "Last played")} {c.GameName}" : c.PowerLabel;
                SpotAction = "Stream";
                break;
            case FriendViewModel f:
                SpotTitle = f.Gamertag; SpotSource = "Friend online"; SpotIcon = "Icon.Friends";
                SpotLine = f.Status; SpotAction = "";
                break;
            default:
                SpotTitle = ""; SpotLine = ""; SpotAction = "";
                break;
        }
    }

    /// <summary>The spotlight's Play (for a mouse; A on the tile does the same).</summary>
    [RelayCommand]
    private void PlaySpot()
    {
        switch (_spotItem)
        {
            case Home.HomeTileViewModel t: Run(t.PlayCommand, t); break;
            case CloudGameViewModel c: Run(Cloud.StartStreamCommand, c); break;
            case ConsoleItemViewModel c: Run(Consoles.StartStreamCommand, c); break;
        }
    }

    /// <summary>"3 hours ago", "yesterday", "12 Nov".</summary>
    public static string Ago(DateTimeOffset at)
    {
        var d = DateTimeOffset.Now - at;
        if (d.TotalMinutes < 2) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} minutes ago";
        if (d.TotalHours < 24) return (int)d.TotalHours == 1 ? "an hour ago" : $"{(int)d.TotalHours} hours ago";
        if (d.TotalDays < 2) return "yesterday";
        if (d.TotalDays < 7) return $"{(int)d.TotalDays} days ago";
        return at.ToLocalTime().ToString("d MMM");
    }

    // ---- Search: an on-screen keyboard and results from every device ------------------------------------------------

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool SearchOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSearchText))] public partial string SearchText { get; set; } = "";
    public bool HasSearchText => SearchText.Length > 0;
    /// <summary>Your games on every device that match.</summary>
    public ObservableCollection<Home.HomeTileViewModel> SearchResults { get; } = [];
    public bool HasSearchResults => SearchResults.Count > 0;
    public bool NoSearchResults => HasSearchText && !HasSearchResults;
    /// <summary>The keyboard was opened on the Store tab: it searches every store instead of your games.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchingLibrary), nameof(SearchHint))] public partial bool SearchStore { get; set; }
    public bool SearchingLibrary => !SearchStore;
    public string SearchHint => SearchStore ? "Search every store" : "Search all your games";

    /// <summary>The on-screen keyboard's letter rows (space, delete and clear are their own buttons).</summary>
    public IReadOnlyList<IReadOnlyList<string>> KeyRows { get; } =
    [
        ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
        ["Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P"],
        ["A", "S", "D", "F", "G", "H", "J", "K", "L", "'"],
        ["Z", "X", "C", "V", "B", "N", "M", "-", ":", "&"],
    ];

    partial void OnSearchOpenChanged(bool value) => FocusRequested?.Invoke();
    partial void OnSearchTextChanged(string value) { if (SearchStore) Store.Search = value; else FindNow(); }

    /// <summary>Y (or Menu › Search): the keyboard, with the last search still there.</summary>
    [RelayCommand]
    public void OpenSearch()
    {
        CloseOverlays();
        SearchStore = IsStoreTab;
        if (SearchStore) SearchText = Store.Search; // the store's own search, to change
        SearchOpen = true;
        if (!SearchStore) FindNow();
    }

    /// <summary>The on-screen keyboard is up: for a search, or to name something.</summary>
    public bool Typing => SearchOpen || PromptOpen;
    private string Typed { get => PromptOpen ? PromptText : SearchText; set { if (PromptOpen) PromptText = value; else SearchText = value; } }
    [RelayCommand] private void Type(string? key) { if (key is { Length: > 0 } && Typed.Length < 40) Typed += key.ToLowerInvariant(); }
    [RelayCommand] public void Space() { if (Typed.Length > 0 && !Typed.EndsWith(' ')) Typed += " "; }
    [RelayCommand] public void Backspace() { if (Typed.Length > 0) Typed = Typed[..^1]; }
    [RelayCommand] private void ClearSearch() => Typed = "";

    private void FindNow()
    {
        var mine = Home.Find(SearchText, 40);
        SyncList(SearchResults, mine);
        OnPropertyChanged(nameof(HasSearchResults)); OnPropertyChanged(nameof(NoSearchResults));
    }

    private static void SyncList<T>(ObservableCollection<T> target, IReadOnlyList<T> want)
    {
        if (target.SequenceEqual(want)) return;
        target.Clear();
        foreach (var x in want) target.Add(x);
    }

    // ---- Clock -----------------------------------------------------------------------------------------------
    private readonly Avalonia.Threading.DispatcherTimer _clock;
    [ObservableProperty] public partial string Clock { get; set; } = "";
    private void Tick() => Clock = DateTime.Now.ToString("HH:mm");

    /// <summary>XSTREAM_DEMO_COUCH=1 (testing): sample consoles, games, cloud games and friends; nothing is fetched or started.</summary>
    /// <param name="art">Made-up games with drawn art (title -> file) instead of sample real ones, for pictures.</param>
    /// <param name="posters">Cover art for the cloud library row (title -> file); else the games in <paramref name="art"/>.</param>
    public void Demo(IReadOnlyDictionary<string, string>? art = null, IReadOnlyDictionary<string, string>? posters = null)
    {
        // With art: the consoles only, and the Home page's made-up games on every device (with their drawn art); the
        // sample cloud library goes in the cloud row. Without: sample real games, plus a PC and a PlayStation.
        Consoles.DemoGames(art is not null ? "remote-off" : "1", art);
        if (art is not null) Home.DemoOriginal(art); else Home.Demo(null, xbox: false);
        string[] cloud = posters is not null ? [.. posters.Keys] : art is not null ? [.. art.Keys.Reverse()]
            : ["Fortnite", "Forza Horizon 5", "Halo Infinite", "Starfield", "Sea of Thieves", "Hellblade II", "Avowed", "Palworld"];
        var into = art is not null ? Cloud.Games : Cloud.Recent;
        Cloud.Recent.Clear();
        foreach (var (n, i) in cloud.Select((n, i) => (n, i)))
        {
            var vm = new CloudGameViewModel(new CloudGame($"DEMO{i}", $"9DEMO{i:D7}", n, "Xbox Game Studios", null, null, null, true, i == 0),
                Cloud.Library, Cloud.StartStreamCommand);
            if ((posters ?? art)?.GetValueOrDefault(n) is { } path)
                try { using var f = File.OpenRead(path); vm.Poster = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(f, 480); } catch { }
            into.Add(vm);
        }
        Friends.Online.Clear();
        var now = DateTimeOffset.UtcNow;
        Friends.Online.Add(new FriendViewModel(new Friend("1", "PixelPilot", null, true, true, "1", "Forza Horizon 5", "Racing in Mexico", "", null), now));
        Friends.Online.Add(new FriendViewModel(new Friend("2", "Moonbeam42", null, true, false, "2", "Halo Infinite", null, "", null), now));
        Friends.Online.Add(new FriendViewModel(new Friend("3", "QuietOtter", null, true, false, null, null, null, "", null), now));
        Friends.DemoLoaded();
        OnPropertyChanged(nameof(HasFriends));
        Home.Refresh();
    }

    // ---- Gaming boost: background apps, notifications, power, services out of the way while couch mode is on -------

    private XStream.Core.Boost.BoostState? _boost;
    private Task? _boosting;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool BoostOpen { get; set; }
    private bool _boostSummaryHooked;
    [ObservableProperty] public partial bool BoostBusy { get; set; }
    [ObservableProperty] public partial string BoostCheck { get; set; } = "";
    [ObservableProperty] public partial string BoostUpdate { get; set; } = "";
    public ObservableCollection<XStream.Core.Boost.BoostStep> BoostSteps { get; } = [];
    /// <summary>The details view's choices: keep an app running, pause services, close a heavy program, boost on/off.</summary>
    public ObservableCollection<BoostRow> BoostRows { get; } = [];
    private List<BoostRow> _heavyRows = [];
    private List<XStream.Core.Boost.HeavyApp> _heavy = [];
    /// <summary>The summary view (one line and Let's play) or the details (every step and choice).</summary>
    [ObservableProperty] public partial bool BoostDetails { get; set; }
    partial void OnBoostDetailsChanged(bool value) => FocusRequested?.Invoke();
    [RelayCommand] private void ShowBoostDetails() => BoostDetails = true;
    [RelayCommand] private void HideBoostDetails() => BoostDetails = false;

    /// <summary>"Closed OneDrive, Teams · notifications off · best performance".</summary>
    public string BoostSummary
    {
        get
        {
            var parts = BoostSteps.Where(st => st.Done).Select(st => st.Title switch
            {
                "Background apps" => st.Detail,
                "Notifications" => "notifications off",
                "Windows Game Mode" => "Game Mode on",
                "Power mode" or "Power profile" => st.Detail.ToLowerInvariant(),
                "File indexing" => "file indexing paused",
                _ => st.Detail,
            }).Where(x => x.Length > 0).ToList();
            if (parts.Count == 0) return BoostSteps.Count == 0 ? "" : string.Join(" · ", BoostSteps.Select(st => st.Detail));
            parts[0] = char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>"Google Chrome and Visual Studio Code are using a lot. Details to close them."</summary>
    public string HeavySummary => _heavy.Count switch
    {
        0 => "",
        1 => $"{_heavy[0].Name} is using a lot. Close it from Details.",
        2 => $"{_heavy[0].Name} and {_heavy[1].Name} are using a lot. Close them from Details.",
        _ => $"{_heavy[0].Name}, {_heavy[1].Name} and {_heavy.Count - 2} more are using a lot. Close them from Details.",
    };
    public bool HasHeavySummary => _heavy.Count > 0;

    private void SetHeavy(List<XStream.Core.Boost.HeavyApp> heavy)
    {
        _heavy = heavy;
        _heavyRows = heavy.Select(h => new BoostRow(h.Name, h.Usage, "Close", () =>
        {
            Consoles.Say($"Closing {h.Name}…");
            Task.Run(() => XStream.Core.Boost.HeavyApps.Close(h)).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                BoostSteps.Add(new("Closed", h.Name, true));
                FindHeavy();
            }));
        })).ToList();
        OnPropertyChanged(nameof(HeavySummary));
        OnPropertyChanged(nameof(HasHeavySummary));
        FillBoostActions();
    }

    private void FindHeavy()
    {
        var skip = _main.Power.Running.Where(r => r.ProcessId is not null).Select(r => r.ProcessId!.Value).ToList();
        Task.Run(() =>
        {
            var heavy = XStream.Core.Boost.HeavyApps.Find(skip).ToList();
            Avalonia.Threading.Dispatcher.UIThread.Post(() => SetHeavy(heavy));
        });
    }

    /// <summary>Couch mode started: boost (unless it's turned off), and show what was done.</summary>
    private void StartBoost()
    {
        var o = XStream.Core.Boost.BoostOptions.Load();
        if (!o.Enabled || _boost is not null || _boosting is not null) return;
        BoostSteps.Clear();
        // Demos and screenshots never touch the computer: they show what a boost looks like.
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal)))
        {
            if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BOOST") != "1") return;
            foreach (var st in new XStream.Core.Boost.BoostStep[]
                     {
                         new("Background apps", "Closed OneDrive, Microsoft Teams, Widgets", true),
                         new("Notifications", "Off until you quit Vexel", true),
                         new("Windows Game Mode", "On", true),
                         new("Power mode", "Best performance", true),
                     })
                BoostSteps.Add(st);
            _boost = new XStream.Core.Boost.BoostState { Closed = [new("OneDrive", "", null), new("Microsoft Teams", "", null)] };
            ShowBoost();
            _boost = null;
            return;
        }
        BoostBusy = true;
        ShowBoost();
        _boosting = Task.Run(async () =>
        {
            await XStream.Core.Boost.GameBoost.RestoreLeftoverAsync(Services.StreamLauncher.Trace); // a crash's leftovers first
            var (state, steps) = await XStream.Core.Boost.GameBoost.ApplyAsync(o, Services.StreamLauncher.Trace);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                _boost = state;
                _boosting = null;
                BoostBusy = false;
                foreach (var st in steps) BoostSteps.Add(st);
                FillBoostActions();
            });
        });
    }

    /// <summary>Everything the boost changed goes back.</summary>
    public void EndBoost()
    {
        var state = _boost;
        _boost = null;
        if (state is null) return;
        _ = Task.Run(() => XStream.Core.Boost.GameBoost.RestoreAsync(state, Services.StreamLauncher.Trace));
    }

    /// <summary>Quitting Vexel: put things back before it goes (a few seconds at most).</summary>
    public void EndBoostNow()
    {
        var state = _boost;
        _boost = null;
        if (state is not null) XStream.Core.Boost.GameBoost.RestoreAsync(state).Wait(TimeSpan.FromSeconds(8));
    }

    /// <summary>The "Ready to play" panel: what the boost did, a quick check of the computer, and the choices.</summary>
    private void ShowBoost()
    {
        if (!_boostSummaryHooked)
        {
            _boostSummaryHooked = true;
            BoostSteps.CollectionChanged += (_, _) => OnPropertyChanged(nameof(BoostSummary));
        }
        BoostDetails = false;
        OnPropertyChanged(nameof(BoostSummary));
        var (free, total, plugged, battery) = XStream.Core.Boost.GameBoost.Check();
        var parts = new List<string>();
        if (free is { } f && total is { } t) parts.Add($"{f:0.#} GB of {t:0.#} GB memory free");
        else if (total is { } t2) parts.Add($"{t2:0.#} GB memory");
        parts.Add(plugged ? (battery is { } b ? $"plugged in ({b}%)" : "plugged in") : battery is { } b2 ? $"on battery ({b2}%)" : "on battery");
        BoostCheck = string.Join("  ·  ", parts);
        var u = _main.Updates;
        BoostUpdate = u.Ready is { } r ? $"Vexel {r.Version} is ready: it installs when Vexel restarts" : u.Status is { Length: > 0 } s ? s : "Checking for a Vexel update…";
        if (!XStream.Core.Boost.BoostOptions.Load().Enabled && _boost is null) { BoostSteps.Clear(); BoostSteps.Add(new("Gaming boost", "Off", false)); }
        FillBoostActions();
        BoostOpen = true;
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BOOST") != "1") FindHeavy();
        else SetHeavy([new("Google Chrome", [1], 2.4, 12), new("Visual Studio Code", [2], 1.1, 1)]);
        BoostDetails = Environment.GetEnvironmentVariable("XSTREAM_DEMO_BOOST_DETAILS") == "1";
    }

    private void FillBoostActions()
    {
        var o = XStream.Core.Boost.BoostOptions.Load();
        BoostRows.Clear();
        if (_boost is { } st)
            foreach (var app in st.Closed.Select(c => c.Name).Distinct().ToList())
                BoostRows.Add(new BoostRow(app, "Closed while you play", "Keep running", () =>
                {
                    var opts = XStream.Core.Boost.BoostOptions.Load();
                    (opts with { KeepRunning = [.. opts.KeepRunning, app] }).Save();
                    XStream.Core.Boost.GameBoost.Keep(st, app);
                    BoostSteps.Add(new("Background apps", $"{app} started again, and stays running next time", true));
                    FillBoostActions();
                }));
        if (o.Enabled && OperatingSystem.IsWindows() && !o.PauseServices && _boost is not null)
            BoostRows.Add(new BoostRow("Windows services", "Search indexing, SysMain, Windows Update (asks permission)", "Pause", async () =>
            {
                (o with { PauseServices = true }).Save();
                BoostBusy = true;
                var step = await XStream.Core.Boost.GameBoost.PauseServicesAsync(_boost!, Services.StreamLauncher.Trace);
                BoostBusy = false;
                BoostSteps.Add(step);
                FillBoostActions();
            }));
        foreach (var r in _heavyRows) BoostRows.Add(r);
        BoostRows.Add(o.Enabled
            ? new BoostRow("Gaming boost", "On when couch mode starts", "Turn off", () =>
            {
                (o with { Enabled = false }).Save();
                EndBoost();
                CloseOverlays();
                Consoles.Say("Gaming boost is off: everything it changed is back.");
            })
            : new BoostRow("Gaming boost", "Off", "Turn on", () => { (o with { Enabled = true }).Save(); CloseOverlays(); StartBoost(); }));
    }
}
