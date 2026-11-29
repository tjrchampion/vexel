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

/// <summary>
/// Couch mode: the launcher as big rows for a TV, driven by a controller. The rows are the Home page's (every device:
/// jump back in, then each console, PC and PlayStation), the cloud library, your consoles and friends online; it holds
/// no logic of its own for streaming or the lists, so both layouts always agree. This adds only what's couch-only: on
/// or off, the spotlight on the focused item, search with an on-screen keyboard, the options and menu panels, and
/// "Exit couch mode?".
/// </summary>
public sealed partial class CouchViewModel : ObservableObject
{
    private const int CloudRow = 24;
    private readonly MainViewModel _main;
    private bool _settingWas;

    public CouchViewModel(MainViewModel main)
    {
        _main = main;
        _settingWas = main.Settings.Current.CouchMode;
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.IsSignedIn)) { NotifyShown(); if (main.IsSignedIn && IsOn) LoadRows(); } };
        main.Stream.PropertyChanged += OnStreamChanged;
        // The Settings toggle switches straight away (and a change made in another window or the stream too).
        main.Settings.Changed += s =>
        {
            if (s.CouchMode == _settingWas) return;
            _settingWas = s.CouchMode;
            if (s.CouchMode) Enter(CouchStart.Setting); else if (Reason == CouchStart.Setting) Leave();
        };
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

    /// <summary>The cloud row: recently played first, then the rest of the library (the first few dozen).</summary>
    public ObservableCollection<CloudGameViewModel> CloudGames { get; } = [];
    public bool HasCloud => CloudGames.Count > 0;
    public bool HasFriends => Friends.Online.Count > 0;
    public bool HasGames => Consoles.Games.Count > 0;

    // ---- On and off ------------------------------------------------------------------------------------------

    /// <summary>Couch mode is on for this session (it may be hidden for a moment: see <see cref="ShowCouch"/>).</summary>
    [ObservableProperty] public partial bool IsOn { get; set; }
    /// <summary>Why it came on (leaving from Big Picture doesn't change the setting; leaving one turned on in Settings does).</summary>
    public CouchStart Reason { get; private set; }
    /// <summary>Settings opened from the couch menu: the usual layout until B brings the couch back.</summary>
    [ObservableProperty] public partial bool Peeking { get; set; }

    /// <summary>
    /// The couch layout is what's on screen (not looking at Settings, not back from a stream's menu). No Xbox account
    /// is needed: its rows are empty then, and the "Connect your Xbox account" card offers the phone sign-in.
    /// </summary>
    public bool ShowCouch => IsOn && !Peeking && !Stream.IsAway;
    /// <summary>The sidebar and pages are on screen instead.</summary>
    public bool ShowDesktop => !ShowCouch;

    partial void OnIsOnChanged(bool value) { NotifyShown(); if (value) { _clock.Start(); Tick(); } else _clock.Stop(); }
    partial void OnPeekingChanged(bool value) => NotifyShown();

    private void NotifyShown()
    {
        OnPropertyChanged(nameof(ShowCouch)); OnPropertyChanged(nameof(ShowDesktop));
        FocusRequested?.Invoke();
    }

    private void OnStreamChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StreamViewModel.IsAway)) NotifyShown();
        if (e.PropertyName is nameof(StreamViewModel.IsRunning)) { OnPropertyChanged(nameof(IsStreaming)); CloseOverlays(); }
    }

    /// <summary>A stream is running (connecting or live) while the couch is on screen: the "Back to game" bar.</summary>
    public bool IsStreaming => Stream.IsRunning;

    public void Enter(CouchStart why)
    {
        if (why == CouchStart.Off) return;
        Reason = why;
        Peeking = false;
        CloseOverlays();
        Home.ShowEverything();
        IsOn = true;
        if (_main.IsSignedIn) LoadRows();
    }

    /// <summary>Back to the usual layout. Turned on in Settings: the setting goes off too, so it stays off next time.</summary>
    [RelayCommand]
    private void Leave()
    {
        CloseOverlays();
        Peeking = false;
        IsOn = false;
        if (_main.Settings.Current.CouchMode)
        {
            _settingWas = false;
            _main.Settings.Update(s => s with { CouchMode = false });
        }
        Reason = CouchStart.Off;
    }

    /// <summary>The rows come from the pages, which load when they're opened: open them, as it were.</summary>
    private void LoadRows()
    {
        _main.SelectedNav = _main.Nav.First(n => n.Page == _main.Consoles); // Consoles: Y and the Menu button act on it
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
        var want = Cloud.Recent.Concat(Cloud.Games).Distinct().Take(CloudRow).ToList();
        if (want.SequenceEqual(CloudGames)) return;
        CloudGames.Clear();
        foreach (var g in want) { CloudGames.Add(g); g.LoadArt(); }
        OnPropertyChanged(nameof(HasCloud));
    }

    // ---- Back, menu, options ---------------------------------------------------------------------------------

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool AskingExit { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay))] public partial bool MenuOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverlay), nameof(HasOptions))] public partial string OptionsTitle { get; set; } = "";
    public bool HasOptions => OptionsTitle.Length > 0;
    public bool HasOverlay => AskingExit || MenuOpen || HasOptions || SearchOpen;
    public ObservableCollection<CouchAction> Options { get; } = [];
    public ObservableCollection<CouchAction> MenuItems { get; private set; } = [];

    /// <summary>The controller should land somewhere new (a panel opened or closed, the layout switched).</summary>
    public event Action? FocusRequested;
    /// <summary>LB / RB: the view moves focus to the row above or below.</summary>
    public event Action<int>? RowJumpRequested;

    partial void OnAskingExitChanged(bool value) => FocusRequested?.Invoke();
    partial void OnMenuOpenChanged(bool value) => FocusRequested?.Invoke();
    partial void OnOptionsTitleChanged(string value) => FocusRequested?.Invoke();

    /// <summary>B / Escape. True when couch mode used it: closes a panel, comes back from Settings, or asks to leave.</summary>
    public bool Back()
    {
        if (!IsOn) return false;
        if (Peeking) { if (!Stream.IsAway) Peeking = false; return !Stream.IsAway; }
        if (!ShowCouch) return false;
        if (HasOverlay) { CloseOverlays(); return true; }
        AskingExit = true;
        return true;
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        AskingExit = false;
        SearchOpen = false;
        MenuOpen = false;
        OptionsTitle = "";
        Options.Clear();
    }

    /// <summary>The Menu button: Settings, leave couch mode, quit.</summary>
    [RelayCommand]
    public void ToggleMenu()
    {
        if (MenuOpen) { MenuOpen = false; return; }
        CloseOverlays();
        MenuItems =
        [
            new("Search", "Icon.Search", OpenSearch),
            new("Refresh", "Icon.Refresh", () => { CloseOverlays(); Refresh(); }),
            new("Settings", "Icon.Settings", () => { CloseOverlays(); Peeking = true; _main.SelectedNav = _main.Nav.First(n => n.Page == _main.SettingsPage); }),
            new("Exit couch mode", "Icon.Grid", Leave),
            new("Quit Vexel", "Icon.Power", () => { CloseOverlays(); _main.ExitCommand.Execute(null); }),
        ];
        OnPropertyChanged(nameof(MenuItems));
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
                SpotLine = t.HasStatus && !t.Ready ? t.Status! : string.Join("  ·  ", new[] { t.IsCloud ? "" : t.DeviceName, played }.Where(x => x.Length > 0));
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
    /// <summary>Cloud library games that match and aren't already in <see cref="SearchResults"/>.</summary>
    public ObservableCollection<CloudGameViewModel> SearchCloud { get; } = [];
    public bool HasSearchResults => SearchResults.Count > 0;
    public bool HasSearchCloud => SearchCloud.Count > 0;
    public bool NoSearchResults => HasSearchText && !HasSearchResults && !HasSearchCloud;

    /// <summary>The on-screen keyboard's letter rows (space, delete and clear are their own buttons).</summary>
    public IReadOnlyList<IReadOnlyList<string>> KeyRows { get; } =
    [
        ["1", "2", "3", "4", "5", "6", "7", "8", "9", "0"],
        ["Q", "W", "E", "R", "T", "Y", "U", "I", "O", "P"],
        ["A", "S", "D", "F", "G", "H", "J", "K", "L", "'"],
        ["Z", "X", "C", "V", "B", "N", "M", "-", ":", "&"],
    ];

    partial void OnSearchOpenChanged(bool value) => FocusRequested?.Invoke();
    partial void OnSearchTextChanged(string value) => FindNow();

    /// <summary>Y (or Menu › Search): the keyboard, with the last search still there.</summary>
    [RelayCommand]
    public void OpenSearch()
    {
        if (!ShowCouch) return;
        CloseOverlays();
        SearchOpen = true;
        FindNow();
    }

    [RelayCommand] private void Type(string? key) { if (key is { Length: > 0 } && SearchText.Length < 40) SearchText += key.ToLowerInvariant(); }
    [RelayCommand] public void Space() { if (SearchText.Length > 0 && !SearchText.EndsWith(' ')) SearchText += " "; }
    [RelayCommand] public void Backspace() { if (SearchText.Length > 0) SearchText = SearchText[..^1]; }
    [RelayCommand] private void ClearSearch() => SearchText = "";

    private void FindNow()
    {
        var mine = Home.Find(SearchText, 30);
        SyncList(SearchResults, mine);
        var names = new HashSet<string>(mine.Select(t => t.Title), StringComparer.OrdinalIgnoreCase);
        var cloud = SearchText.Trim().Length == 0 ? [] : Cloud.Recent.Concat(Cloud.Games).Distinct()
            .Where(g => GameLibrary.Matches(g.Name, SearchText.Trim()) && !names.Contains(g.Name)).Take(24).ToList();
        SyncList(SearchCloud, cloud);
        foreach (var g in cloud) g.LoadArt();
        OnPropertyChanged(nameof(HasSearchResults)); OnPropertyChanged(nameof(HasSearchCloud)); OnPropertyChanged(nameof(NoSearchResults));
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
        OnPropertyChanged(nameof(HasFriends));
        FillCloud();
    }
}
