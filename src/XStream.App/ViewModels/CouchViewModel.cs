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
/// Couch mode: the launcher as big rows for a TV (consoles, your games, cloud, friends online), driven by a
/// controller. It holds no logic of its own for streaming or the lists: the rows are the Consoles, Cloud and
/// Friends pages' own collections and commands, so both layouts always agree. This adds only what's couch-only:
/// on or off, the options and menu panels, and "Exit couch mode?".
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
    public bool HasOverlay => AskingExit || MenuOpen || HasOptions;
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

    // ---- Clock -----------------------------------------------------------------------------------------------
    private readonly Avalonia.Threading.DispatcherTimer _clock;
    [ObservableProperty] public partial string Clock { get; set; } = "";
    private void Tick() => Clock = DateTime.Now.ToString("HH:mm");

    /// <summary>XSTREAM_DEMO_COUCH=1 (testing): sample consoles, games, cloud games and friends; nothing is fetched or started.</summary>
    public void Demo()
    {
        Consoles.DemoGames("1");
        string[] cloud = ["Fortnite", "Forza Horizon 5", "Halo Infinite", "Starfield", "Sea of Thieves", "Hellblade II", "Avowed", "Palworld"];
        Cloud.Recent.Clear();
        foreach (var (n, i) in cloud.Select((n, i) => (n, i)))
            Cloud.Recent.Add(new CloudGameViewModel(new CloudGame($"DEMO{i}", $"9DEMO{i:D7}", n, "Xbox Game Studios", null, null, null, true, i == 0),
                Cloud.Library, Cloud.StartStreamCommand));
        Friends.Online.Clear();
        var now = DateTimeOffset.UtcNow;
        Friends.Online.Add(new FriendViewModel(new Friend("1", "PixelPilot", null, true, true, "1", "Forza Horizon 5", "Racing in Mexico", "", null), now));
        Friends.Online.Add(new FriendViewModel(new Friend("2", "Moonbeam42", null, true, false, "2", "Halo Infinite", null, "", null), now));
        Friends.Online.Add(new FriendViewModel(new Friend("3", "QuietOtter", null, true, false, null, null, null, "", null), now));
        OnPropertyChanged(nameof(HasFriends));
        FillCloud();
    }
}
