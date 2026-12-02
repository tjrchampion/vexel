using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Xbox;
using XStream.Player;

namespace XStream.App.ViewModels;

public sealed partial class ConsoleItemViewModel : ObservableObject
{
    public ConsoleItemViewModel(XboxConsole c, bool lastUsed, IRelayCommand<ConsoleItemViewModel> stream)
    {
        Name = c.DeviceName;
        ServerId = c.ServerId;
        TypeLabel = c.ConsoleType switch
        {
            "XboxSeriesX" => "Xbox Series X",
            "XboxSeriesS" => "Xbox Series S",
            "XboxOneX" => "Xbox One X",
            "XboxOneS" => "Xbox One S",
            "XboxOne" => "Xbox One",
            "" => "Console",
            var t => t,
        };
        (PowerLabel, PowerKind) = c.PowerState switch
        {
            "On" => ("On", "on"),
            "ConnectedStandby" => ("Sleeping, ready to wake", "sleep"),
            "Off" => ("Off", "off"),
            "" => ("Unknown", "off"),
            var p => (p, "off"),
        };
        CanWake = c.PowerState is "On" or "ConnectedStandby";
        WirelessWarning = c.WirelessWarning;
        OutOfHomeWarning = c.OutOfHomeWarning;
        IsLastUsed = lastUsed;
        StreamCommand = stream;
    }

    public string Name { get; }
    public string ServerId { get; }
    public string ShortId => ServerId.Length > 8 ? ServerId[..8] + "…" : ServerId;
    public string TypeLabel { get; }
    public string PowerLabel { get; }
    /// <summary>on | sleep | off (drives the status dot colour).</summary>
    public string PowerKind { get; }
    public bool CanWake { get; }
    public bool WirelessWarning { get; }
    public bool OutOfHomeWarning { get; }
    public bool IsLastUsed { get; }
    public IRelayCommand<ConsoleItemViewModel> StreamCommand { get; }
    public IAsyncRelayCommand<ConsoleItemViewModel>? TurnOffCommand { get; init; }
    public IAsyncRelayCommand<ConsoleItemViewModel>? RestartCommand { get; init; }
    /// <summary>On and not streaming: the card offers Turn off / Restart.</summary>
    public bool ShowPower => IsOn && !IsStreaming;
    partial void OnIsStreamingChanged(bool value) => OnPropertyChanged(nameof(ShowPower));

    /// <summary>A stream to this console is starting or running (the card's button gives way to a status).</summary>
    [ObservableProperty] public partial bool IsStreaming { get; set; }
    /// <summary>Its games are the ones shown under "Your games" (its chip there is highlighted).</summary>
    [ObservableProperty] public partial bool IsGamesTarget { get; set; }
    /// <summary>The picture is up (vs still connecting).</summary>
    [ObservableProperty] public partial bool IsLive { get; set; }
    /// <summary>Shown in the "Now playing" header instead (live or just ended): its card steps aside, no duplicate.</summary>
    [ObservableProperty] public partial bool IsInHeader { get; set; }

    // Game art across the top of the card: what's running on it, else the last game played.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGame))] public partial string GameName { get; set; } = "";
    [ObservableProperty] public partial string GameLabel { get; set; } = "";
    [ObservableProperty] public partial bool IsPlayingNow { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArt))] public partial Avalonia.Media.Imaging.Bitmap? GameArt { get; set; }
    public string GameTitleId { get; private set; } = "";
    public bool HasGame => GameName.Length > 0;
    public bool HasArt => GameArt is not null;
    public bool IsOn => PowerKind == "on";

    private string? _artPath;

    public async void ShowGame(string titleId, string name, string? artPath, bool now)
    {
        GameTitleId = titleId;
        GameName = name;
        IsPlayingNow = now;
        GameLabel = now ? "NOW PLAYING" : "LAST PLAYED";
        if (artPath == _artPath) return;
        _artPath = artPath;
        if (artPath is null) { GameArt = null; return; }
        try
        {
            var bmp = await Task.Run(() =>
            {
                using var f = File.OpenRead(artPath);
                return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(f, 640);
            });
            if (_artPath == artPath) GameArt = bmp; else bmp.Dispose();
        }
        catch { if (_artPath == artPath) GameArt = null; }
    }
}

/// <summary>
/// A game on the Consoles page's "Your games" row: art and name; choosing it starts it on the console and streams.
/// A game that isn't installed but is in the cloud (<see cref="IsInstalled"/> false) streams from the cloud instead.
/// </summary>
public sealed partial class RecentGameViewModel : ObservableObject
{
    public RecentGameViewModel(string name, string titleId, string productId, string consoleName, IAsyncRelayCommand<RecentGameViewModel> play,
        bool installed = true)
    {
        Name = name; TitleId = titleId; ProductId = productId; PlayCommand = play; IsInstalled = installed;
        ShortcutOptions = installed ? LaunchArgs.ForGame(consoleName, productId) : $"--cloud {titleId}";
        // A colour of its own for the tile until (or unless) there's art: the same game always gets the same one.
        int hue = (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(productId) % 360);
        Tint = new Avalonia.Media.SolidColorBrush(Avalonia.Media.HslColor.ToRgb(hue, 0.45, 0.28));
    }

    public string Name { get; }
    public string TitleId { get; }
    public string ProductId { get; }
    /// <summary>Launch options that go straight into this game (Steam, Playnite, a desktop shortcut).</summary>
    public string ShortcutOptions { get; }
    public Avalonia.Media.IBrush Tint { get; }
    public IAsyncRelayCommand<RecentGameViewModel> PlayCommand { get; }
    /// <summary>On the console (vs a recently played game that's only in the cloud).</summary>
    public bool IsInstalled { get; }
    /// <summary>The same game in the cloud library, if it's there: a cloud badge and "Play in the cloud".</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCloud), nameof(ShowCloudButton))] public partial CloudGameViewModel? Cloud { get; set; }
    public bool HasCloud => Cloud is not null;
    /// <summary>Installed and in the cloud: the tile has a small cloud button of its own.</summary>
    public bool ShowCloudButton => IsInstalled && Cloud is not null;
    public IRelayCommand<RecentGameViewModel>? PlayInCloudCommand { get; init; }
    /// <summary>The art file, once there is one (the connecting screen opens on it).</summary>
    public string? ArtPath { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasArt))] public partial Avalonia.Media.Imaging.Bitmap? Art { get; set; }
    public bool HasArt => Art is not null;

    public async Task LoadAsync(string? path)
    {
        if (path is null || path == ArtPath) return;
        ArtPath = path;
        try
        {
            Art = await Task.Run(() => { using var f = File.OpenRead(path); return Avalonia.Media.Imaging.Bitmap.DecodeToWidth(f, 400); });
        }
        catch { /* no art: the tile shows its colour and name */ }
    }
}

/// <summary>Home page: the console list, plus the live stream panel when one is running.</summary>
public sealed partial class ConsolesViewModel : ObservableObject
{
    private readonly XboxService _xbox;
    private readonly SettingsStore _settings;
    private readonly GameArtService _art;

    public ConsolesViewModel(XboxService xbox, SettingsStore settings, StreamViewModel stream, GameArtService art)
    {
        _xbox = xbox;
        _settings = settings;
        _art = art;
        Stream = stream;
        Check = new ConnectionCheckViewModel(settings);
        Check.RunningChanged += _ => { StartStreamCommand.NotifyCanExecuteChanged(); PlayGameCommand.NotifyCanExecuteChanged(); PlayInCloudCommand.NotifyCanExecuteChanged(); CheckConnectionCommand.NotifyCanExecuteChanged(); };
        art.Changed += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { ShowGames(); NotifyController(); });
        settings.Changed += _ => NotifyController();
        // While streaming a console, keep "what's running" current (the header's game and its controller layout).
        _presence = new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(30), Avalonia.Threading.DispatcherPriority.Background,
            async (_, _) => { if (Stream.IsStreaming && !Stream.IsCloud) await _art.RefreshNowPlayingAsync(_settings.Current); });
        stream.RunningChanged += running => { if (running) _presence.Start(); else _presence.Stop(); };
        stream.StreamAgainRequested += id =>
        {
            var c = Consoles.FirstOrDefault(c => c.ServerId == id);
            if (c is not null && StartStreamCommand.CanExecute(c)) StartStreamCommand.Execute(c);
            else if (!id.StartsWith(PlayerHost.CloudPrefix))
                StreamLauncher.Trace($"App: stream again {id}: not started (console found={c is not null}, stream running={Stream.IsRunning}, connection check running={Check.IsRunning})");
        };
        stream.RunningChanged += _ => { SyncCards(); StartStreamCommand.NotifyCanExecuteChanged(); PlayGameCommand.NotifyCanExecuteChanged(); PlayInCloudCommand.NotifyCanExecuteChanged(); CheckConnectionCommand.NotifyCanExecuteChanged(); };
        Consoles.CollectionChanged += (_, _) => { OnPropertyChanged(nameof(ShowYourGames)); OnPropertyChanged(nameof(HasConsoleChoice)); };
        stream.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(StreamViewModel.IsStreaming) or nameof(StreamViewModel.ServerId) or nameof(StreamViewModel.HasHero)) SyncCards();
        };
    }

    public StreamViewModel Stream { get; }
    /// <summary>"Check connection": a short test stream and advice.</summary>
    public ConnectionCheckViewModel Check { get; }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private async Task CheckConnectionAsync(ConsoleItemViewModel? c)
    {
        if (c is null || !CanCheck(c)) return;
        await Check.StartAsync(c.ServerId, c.Name, c.WirelessWarning);
    }

    private bool CanCheck(ConsoleItemViewModel? c) => !Stream.IsRunning && !Check.IsRunning;

    /// <summary>Test connection to the last used console (else the first): from the Sessions page.</summary>
    public async Task TestLastAsync()
    {
        if (!Loaded) await RefreshAsync();
        var c = Consoles.FirstOrDefault(x => x.ServerId == _settings.Current.LastServerId) ?? Consoles.FirstOrDefault();
        if (c is null) { Check.ShowMessage("No console to test", "Vexel couldn't find a console on this account. Refresh the Consoles page and try again."); return; }
        if (Stream.IsRunning) { Check.ShowMessage("A stream is running", "End the stream first: the test needs the console to itself."); return; }
        await CheckConnectionAsync(c);
    }
    public ObservableCollection<ConsoleItemViewModel> Consoles { get; } = [];
    private readonly Avalonia.Threading.DispatcherTimer _presence;

    /// <summary>The console in the "Now playing" header (streaming now, or the session that just ended). Null for cloud.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHeroArt))] public partial ConsoleItemViewModel? ActiveConsole { get; set; }
    public bool HasHeroArt => ActiveConsole?.GameArt is not null;

    private void SyncCards()
    {
        ConsoleItemViewModel? active = null;
        foreach (var c in Consoles)
        {
            bool mine = c.ServerId == Stream.ServerId;
            c.IsStreaming = Stream.IsRunning && mine;
            c.IsLive = Stream.IsStreaming && mine;
            if (mine && (Stream.IsRunning || Stream.HasHero)) active = c;
            c.IsInHeader = mine && Stream.HasHero;
        }
        ActiveConsole = active;
        NotifyController();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] public partial bool IsLoading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError), nameof(IsEmpty))] public partial string Error { get; set; } = "";
    [ObservableProperty] public partial string LastRefreshed { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] public partial bool Loaded { get; set; }

    public bool HasError => Error.Length > 0;
    public bool IsEmpty => Loaded && !IsLoading && !HasError && Consoles.Count == 0;

    /// <summary>Raised when the service says the sign-in is no longer valid (the account now says Reconnect).</summary>
    public event Action? SignInExpired;

    /// <summary>Scroll to a section of the page: "pc" or "ps" (the Accounts page's shortcuts).</summary>
    public event Action<string>? SectionRequested;
    public string WantedSection { get; set; } = "";
    public void ShowSection(string section) { WantedSection = section; SectionRequested?.Invoke(section); }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading || !_xbox.SignedIn) return;
        IsLoading = true;
        Error = "";
        try
        {
            IReadOnlyList<XboxConsole> list;
            try { list = await _xbox.GetConsolesAsync(_settings.Current); }
            // Turned down although it hadn't run out: new service tokens, once, before saying Reconnect.
            catch (XboxApiException ex) when (ex.Status is 401 or 403 && _xbox.RetryAfterRefused(ex)) { list = await _xbox.GetConsolesAsync(_settings.Current); }
            Consoles.Clear();
            var last = _settings.Current.LastServerId;
            foreach (var c in list.OrderByDescending(c => c.ServerId == last).ThenBy(c => c.DeviceName))
                Consoles.Add(new ConsoleItemViewModel(c, c.ServerId == last, StartStreamCommand)
                {
                    IsStreaming = Stream.IsRunning && c.ServerId == Stream.ServerId,
                    TurnOffCommand = TurnOffCommand, RestartCommand = RestartCommand,
                });
            SyncCards();
            LastRefreshed = $"Updated {DateTime.Now:HH:mm}";
            Loaded = true;
            ShowGames();
            _gamesFor.Clear(); // look again: games may have been installed or removed
            _tiles.Clear();
            if (_cloud is { Loaded: false, IsLoading: false } cloud) _ = cloud.RefreshAsync(); // its games show here too
            ShowYourGamesFor(Consoles.FirstOrDefault(x => x.ServerId == GamesConsole?.ServerId) ?? PlayTarget());
            _ = _art.RefreshNowPlayingAsync(_settings.Current);
        }
        catch (XboxApiException ex) when (ex.Status is 401 or 403)
        {
            _xbox.MarkExpired();
            SignInExpired?.Invoke();
        }
        catch (Exception ex)
        {
            Error = PlayerSession.Friendly(ex);
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    // ---- Remote control: power, and starting a game on the console ----------------------------------------
    /// <summary>A short result line under the header ("Turning off Series X…").</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] public partial string Notice { get; set; } = "";
    public bool HasNotice => Notice.Length > 0;

    private async void ShowNotice(string text, int ms = 6000)
    {
        Notice = text;
        await Task.Delay(ms);
        if (Notice == text) Notice = "";
    }

    /// <summary>A result line from elsewhere (e.g. "Added to Steam. Restart Steam to see it.").</summary>
    public void Say(string text) => ShowNotice(text, 9000);

    /// <summary>After "Copy shortcut options" on a game tile.</summary>
    public void ShowShortcutCopied(string game) =>
        ShowNotice($"Copied the launch options for {game}. Add Vexel to Steam or Playnite and paste them into its launch options.", 9000);

    [RelayCommand]
    private async Task TurnOffAsync(ConsoleItemViewModel? c)
    {
        if (c is null) return;
        try { await _xbox.TurnOffAsync(c.ServerId, c.Name); ShowNotice($"Turning off {c.Name}…"); await RefreshSoonAsync(); }
        catch (Exception ex) { ShowNotice($"Couldn't turn off {c.Name}: {PlayerSession.Friendly(ex)}", 9000); }
    }

    [RelayCommand]
    private async Task RestartAsync(ConsoleItemViewModel? c)
    {
        if (c is null) return;
        try { await _xbox.RestartAsync(c.ServerId, c.Name); ShowNotice($"Restarting {c.Name}. It takes about a minute."); }
        catch (Exception ex) { ShowNotice($"Couldn't restart {c.Name}: {PlayerSession.Friendly(ex)}", 9000); }
    }

    private async Task RefreshSoonAsync()
    {
        await Task.Delay(8000);
        if (!Stream.IsRunning) await RefreshAsync();
    }

    // ---- Your games: start a game installed on the console, then stream it ----------------------------------
    /// <summary>The tiles under "Your games" for <see cref="GamesConsole"/> (the first few, or all of them).</summary>
    public ObservableCollection<RecentGameViewModel> Games { get; } = [];
    /// <summary>The console whose games are shown (the last used one to begin with; the chips switch it).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(GamesTitle))] public partial ConsoleItemViewModel? GamesConsole { get; set; }
    public string GamesTitle => GamesConsole is { } c && HasConsoleChoice ? $"Your games on {c.Name}" : "Your games";
    public bool ShowYourGames => Loaded && Consoles.Count > 0;
    public bool HasConsoleChoice => Consoles.Count > 1;
    partial void OnLoadedChanged(bool value) => OnPropertyChanged(nameof(ShowYourGames));

    /// <summary>"Looking for games…", or why there are none (remote features off, nothing installed).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasGamesStatus))] public partial string GamesStatus { get; set; } = "";
    public bool HasGamesStatus => GamesStatus.Length > 0;
    [ObservableProperty] public partial bool IsGamesLoading { get; set; }
    /// <summary>"Show all 37 games" when there are more than fit in a row or two.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMoreGames))] public partial string MoreGamesText { get; set; } = "";
    public bool HasMoreGames => MoreGamesText.Length > 0;
    private const int FirstGames = 12;
    private bool _allGames;

    // Each console's list once fetched (a refresh clears it), and which fetch is current.
    private readonly Dictionary<string, IReadOnlyList<ConsoleGame>> _gamesFor = [];
    private int _gamesAsk;

    // ---- One library: cloud games alongside the console's, a filter (All / On console / Cloud) and search ----
    private CloudViewModel? _cloud;
    // What FillGames last showed, so the filter and search can redo it; tiles are kept so art isn't loaded twice.
    private ConsoleItemViewModel? _shownConsole;
    private IReadOnlyList<ConsoleGame> _shownGames = [];
    private readonly Dictionary<string, RecentGameViewModel> _tiles = [];

    /// <summary>Recently played games that aren't on the console but are in the cloud (or, searching, cloud matches).</summary>
    public ObservableCollection<RecentGameViewModel> CloudGames { get; } = [];
    public bool HasCloudGames => CloudGames.Count > 0;
    [ObservableProperty] public partial string CloudGamesTitle { get; set; } = "";
    /// <summary>The cloud library is loaded: the filter row has something to filter.</summary>
    public bool HasCloudLibrary => _cloud?.Catalogue.Count > 0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilterAll), nameof(FilterConsole), nameof(FilterCloud))] public partial LibraryFilter Filter { get; set; }
    public bool FilterAll => Filter == LibraryFilter.All;
    public bool FilterConsole => Filter == LibraryFilter.Console;
    public bool FilterCloud => Filter == LibraryFilter.Cloud;
    partial void OnFilterChanged(LibraryFilter value) => RebuildLibrary();
    [RelayCommand] private void SetFilter(string mode) => Filter = Enum.TryParse<LibraryFilter>(mode, out var f) ? f : LibraryFilter.All;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSearching))] public partial string Search { get; set; } = "";
    public bool IsSearching => Search.Trim().Length > 0;
    partial void OnSearchChanged(string value) => RebuildLibrary();
    [RelayCommand] private void ClearSearch() => Search = "";
    /// <summary>"No games match…" when the filter or search leaves nothing.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLibraryNote))] public partial string LibraryNote { get; set; } = "";
    public bool HasLibraryNote => LibraryNote.Length > 0;

    /// <summary>A console's games list was fetched: the Cloud page marks which of its games are installed.</summary>
    public event Action? InstalledChanged;

    /// <summary>The cloud library (Cloud page): its games appear here too, and here's installed games appear there.</summary>
    public void UseCloud(CloudViewModel cloud)
    {
        _cloud = cloud;
        cloud.LibraryChanged += () => { OnPropertyChanged(nameof(HasCloudLibrary)); RebuildLibrary(); };
        cloud.UseConsoles(this);
        OnPropertyChanged(nameof(HasCloudLibrary));
    }

    /// <summary>Every console's installed games we know of, last used console first.</summary>
    public InstalledIndex InstalledGames() =>
        new(Consoles.Where(c => _gamesFor.ContainsKey(c.ServerId)).Select(c => (c.Name, _gamesFor[c.ServerId])));

    /// <summary>Every console's installed games we know of (Home), last used console first; raises <see cref="InstalledChanged"/>.</summary>
    public IEnumerable<(ConsoleItemViewModel Console, ConsoleGame Game)> KnownGames() =>
        Consoles.Where(c => _gamesFor.ContainsKey(c.ServerId)).SelectMany(c => _gamesFor[c.ServerId].Select(g => (c, g)));

    /// <summary>A game tile's art on disk (Home): the recently played art if we have it, else downloaded once.</summary>
    public Task<string?> ArtFor(ConsoleGame g) => _art.TileArtAsync(g);

    public string ServerIdOf(string consoleName) => Consoles.FirstOrDefault(c => c.Name == consoleName)?.ServerId ?? "";

    /// <summary>From the Cloud page: start a game on the console it's installed on, and stream it.</summary>
    public async Task PlayOnConsoleAsync(string serverId, ConsoleGame game)
    {
        if (Consoles.FirstOrDefault(c => c.ServerId == serverId) is not { } c)
        {
            StreamLauncher.Trace($"App: play {game.Name}: console {serverId} isn't in the list ({Consoles.Count} consoles)");
            ShowNotice($"Couldn't find the console for {game.Name}. Refresh Devices and try again.", 9000);
            return;
        }
        string? art = null;
        try { art = await _art.TileArtAsync(game); } catch { /* the connecting screen has other art */ }
        await PlayOnAsync(c, game.ProductId, game.TitleId, game.Name, art);
    }

    private void SetGames(string serverId, IReadOnlyList<ConsoleGame> games)
    {
        _gamesFor[serverId] = games;
        InstalledChanged?.Invoke();
    }

    /// <summary>Recently played: console title history first, then cloud history.</summary>
    private IReadOnlyList<PlayedGame> RecentPlays() =>
        [.. _art.Items.Select(i => new PlayedGame(i.TitleId, i.ProductId, i.Name)),
         .. (_cloud?.RecentTitleIds ?? []).Select(id => new PlayedGame(id, null, ""))];

    /// <summary>Fills "Your games" and the cloud row from the console's list, the cloud library, the filter and search.</summary>
    private void RebuildLibrary()
    {
        var c = _shownConsole;
        var cloud = _cloud?.Catalogue ?? CloudCatalogue.Empty;
        var view = GameLibrary.Build(c is null ? [] : _shownGames, RecentPlays(), cloud, Filter, Search, maxCloudOnly: IsSearching ? 24 : 12);
        var installed = _allGames || view.Searching ? view.Installed : view.Installed.Take(FirstGames).ToList();
        MoreGamesText = installed.Count < view.Installed.Count ? $"Show all {view.Installed.Count} games" : "";

        Games.Clear();
        if (c is not null)
            foreach (var e in installed)
            {
                var tile = TileFor(c, e.Game);
                tile.Cloud = e.Cloud is null ? null : _cloud?.Tile(e.Cloud);
                Games.Add(tile);
            }

        CloudGames.Clear();
        foreach (var g in view.CloudOnly)
            if (_cloud?.Tile(g) is { } vm) CloudGames.Add(CloudTileFor(vm));
        CloudGamesTitle = view.Searching ? "In the cloud" : "Not installed? Play it in the cloud now";
        OnPropertyChanged(nameof(HasCloudGames));

        string q = Search.Trim();
        LibraryNote = c is null || _shownGames.Count == 0 || Games.Count > 0 || CloudGames.Count > 0 ? ""
            : q.Length > 0 ? $"No games match \u201c{q}\u201d."
            : Filter == LibraryFilter.Cloud ? $"None of the games on {c.Name} are in the cloud library."
            : "";
    }

    private RecentGameViewModel TileFor(ConsoleItemViewModel c, ConsoleGame g)
    {
        string key = c.ServerId + "|" + g.ProductId;
        if (_tiles.TryGetValue(key, out var tile)) return tile;
        tile = new RecentGameViewModel(g.Name, g.TitleId, g.ProductId, c.Name, PlayGameCommand) { PlayInCloudCommand = PlayInCloudCommand };
        _tiles[key] = tile;
        _ = LoadTileArtAsync(tile, g);
        return tile;
    }

    private RecentGameViewModel CloudTileFor(CloudGameViewModel g)
    {
        string key = "cloud|" + g.Game.TitleId;
        if (_tiles.TryGetValue(key, out var tile)) return tile;
        tile = new RecentGameViewModel(g.Name, g.Game.TitleId, g.Game.ProductId, "", PlayGameCommand, installed: false)
            { PlayInCloudCommand = PlayInCloudCommand, Cloud = g };
        _tiles[key] = tile;
        _ = LoadCloudArtAsync(tile, g.Game);
        return tile;
    }

    /// <summary>Art for a cloud-only tile: what the art cache already has for it (played on a console once), else the cloud's wide art.</summary>
    private async Task LoadCloudArtAsync(RecentGameViewModel tile, CloudGame g)
    {
        try
        {
            var have = _art.Items.FirstOrDefault(i => string.Equals(i.ProductId, g.ProductId, StringComparison.OrdinalIgnoreCase));
            await tile.LoadAsync(have?.Path ?? (_cloud is null ? null : await _cloud.Library.ArtAsync(g, hero: true)));
        }
        catch { /* plain tile */ }
    }

    /// <summary>Stream the cloud version of a game (the same as choosing it on the Cloud page).</summary>
    [RelayCommand(CanExecute = nameof(CanPlayGame))]
    private void PlayInCloud(RecentGameViewModel? game)
    {
        if (game?.Cloud is { } g && g.StreamCommand.CanExecute(g)) g.StreamCommand.Execute(g);
    }

    [RelayCommand]
    private void ShowGamesOn(ConsoleItemViewModel? c)
    {
        if (c is null || c == GamesConsole) return;
        _allGames = false;
        ShowYourGamesFor(c);
    }

    [RelayCommand]
    private void ShowAllGames()
    {
        _allGames = true;
        if (GamesConsole is { } c && _gamesFor.TryGetValue(c.ServerId, out var list)) FillGames(c, list);
    }

    private async void ShowYourGamesFor(ConsoleItemViewModel? c)
    {
        foreach (var x in Consoles) x.IsGamesTarget = x == c;
        GamesConsole = c;
        if (c is null) { _shownConsole = null; _shownGames = []; RebuildLibrary(); GamesStatus = ""; MoreGamesText = ""; return; }
        if (_gamesFor.TryGetValue(c.ServerId, out var known)) { GamesStatus = known.Count == 0 ? $"No games installed on {c.Name}." : ""; FillGames(c, known); return; }

        int ask = ++_gamesAsk;
        _shownConsole = c; _shownGames = []; RebuildLibrary(); MoreGamesText = "";
        IsGamesLoading = true;
        GamesStatus = $"Looking for games on {c.Name}…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var games = await _xbox.GetConsoleGamesAsync(c.ServerId, c.Name, _settings.Current, cts.Token);
            if (ask != _gamesAsk) return;
            SetGames(c.ServerId, games);
            GamesStatus = games.Count == 0 ? $"No games installed on {c.Name}." : "";
            FillGames(c, games);
        }
        catch (Exception ex)
        {
            if (ask != _gamesAsk) return;
            GamesStatus = ex is ConsoleCommandException { Code: "RemoteManagementDisabled" } || (ex is XboxApiException { Status: 404 } && ex is not ConsoleCommandException)
                ? $"To start games from here, turn on remote features on {c.Name}: Settings › Devices & connections › Remote features."
                : $"Couldn't see the games on {c.Name}: {Plain(ex)}";
        }
        finally { if (ask == _gamesAsk) IsGamesLoading = false; }
    }

    private void FillGames(ConsoleItemViewModel c, IReadOnlyList<ConsoleGame> games)
    {
        _shownConsole = c;
        _shownGames = games;
        RebuildLibrary();
    }

    private async Task LoadTileArtAsync(RecentGameViewModel tile, ConsoleGame g)
    {
        try { await tile.LoadAsync(await _art.TileArtAsync(g)); } catch { /* plain tile */ }
    }

    /// <summary>XSTREAM_DEMO_GAMES=1|remote-off|starting|cloud|search:text (testing): sample consoles and games, no network; nothing is started.</summary>
    public void DemoGames(string mode, IReadOnlyDictionary<string, string>? art = null)
    {
        Consoles.Clear();
        Consoles.Add(new ConsoleItemViewModel(new XboxConsole("Living Room", "F4000ABC0001", "ConnectedStandby", "XboxSeriesX", false, false), true, StartStreamCommand));
        Consoles.Add(new ConsoleItemViewModel(new XboxConsole("Bedroom", "F4000ABC0002", "On", "XboxSeriesS", false, false), false, StartStreamCommand));
        Loaded = true;
        OnPropertyChanged(nameof(ShowYourGames)); OnPropertyChanged(nameof(HasConsoleChoice)); OnPropertyChanged(nameof(GamesTitle));
        var c = Consoles[0];
        foreach (var x in Consoles) x.IsGamesTarget = x == c;
        GamesConsole = c;
        OnPropertyChanged(nameof(GamesTitle));
        if (art is not null)
        {
            Consoles[0].ShowGame("1000", art.Keys.First(), art.Values.First(), now: false);
            Consoles[1].ShowGame("1002", art.Keys.ElementAt(2), art.Values.ElementAt(2), now: true);
        }
        if (mode == "remote-off")
        {
            GamesStatus = $"To start games from here, turn on remote features on {c.Name}: Settings › Devices & connections › Remote features.";
            return;
        }
        // With art (couch mode's picture): made-up games with drawn art, so no real game's name or artwork appears.
        string[] names = art is not null ? [.. art.Keys]
            : ["Forza Horizon 5", "Halo Infinite", "Starfield", "Sea of Thieves", "Minecraft", "Microsoft Flight Simulator",
               "Gears 5", "Hi-Fi Rush", "Grounded", "Ori and the Will of the Wisps", "Pentiment", "Psychonauts 2", "Age of Empires II", "Halo MCC"];
        var games = names.Select((n, i) => new ConsoleGame((1000 + i).ToString(), $"9DEMO{i:D7}", n, null, null)).ToList();
        // A sample cloud library too: some of these games are in it, and some recently played ones aren't installed.
        _cloud?.Demo();
        SetGames(c.ServerId, games);
        // "cloud": the Cloud filter; "search:halo": that search.
        if (mode == "cloud") Filter = LibraryFilter.Cloud;
        if (mode.StartsWith("search:")) Search = mode["search:".Length..];
        FillGames(c, games);
        if (art is not null)
            foreach (var tile in Games) if (art.TryGetValue(tile.Name, out var path)) _ = tile.LoadAsync(path);
        if (mode == "starting") Stream.Demo("starting", c.ServerId, c.Name);
    }

    private ConsoleItemViewModel? PlayTarget() =>
        Consoles.FirstOrDefault(x => x.IsLastUsed && x.CanWake) ?? Consoles.FirstOrDefault(x => x.CanWake) ?? Consoles.FirstOrDefault();

    /// <summary>Start the game on the console whose games are shown (waking it), then stream it.</summary>
    [RelayCommand(CanExecute = nameof(CanPlayGame))]
    private async Task PlayGameAsync(RecentGameViewModel? game)
    {
        if (game is { IsInstalled: false }) { PlayInCloud(game); return; }
        var c = GamesConsole ?? PlayTarget();
        if (game is null || c is null || Stream.IsRunning) return;
        await PlayOnAsync(c, game.ProductId, game.TitleId, game.Name, game.ArtPath);
    }

    private bool CanPlayGame(RecentGameViewModel? game) => !Stream.IsRunning && !Check.IsRunning;

    /// <summary>
    /// Starts the stream straight away (its connecting screen says "Starting the game on…" and wakes the console)
    /// and, alongside it, wakes the console through remote control, waits for it, and starts the game. If the game
    /// can't be started the stream carries on to the console's Home, and the connecting screen and a notice say why.
    /// </summary>
    public async Task PlayOnAsync(ConsoleItemViewModel c, string productId, string titleId, string name, string? artPath = null)
    {
        if (Stream.IsRunning) { StreamLauncher.Trace($"App: play {name}: not started, a stream is marked as running"); return; }
        _settings.Update(s => s with { LastServerId = c.ServerId });
        var art = _art.StartingWith(titleId);
        if (artPath is not null && art.FirstOrDefault()?.Path != artPath) art = [new GameArt(name, artPath, titleId), .. art.Where(a => a.Path != artPath)];
        Stream.Art = art;
        Stream.Start(c, _settings.Current.Profile, name);
        if (!Stream.IsRunning) return;

        // Stop trying if the stream is cancelled while the console wakes: a game nobody's watching shouldn't start.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        void Stopped(bool running) { if (!running) cts.Cancel(); }
        Stream.RunningChanged += Stopped;
        try
        {
            await _xbox.StartGameAsync(c.ServerId, c.Name, productId, cts.Token);
        }
        catch (OperationCanceledException) when (!Stream.IsRunning) { }
        catch (Exception ex)
        {
            string why = $"Couldn't start {name}: {Plain(ex)}";
            if (Stream.IsRunning && Stream.ServerId == c.ServerId) Stream.GameProblem = why + " Streaming the console's Home instead.";
            ShowNotice(why, 12000);
        }
        finally { Stream.RunningChanged -= Stopped; }
    }

    /// <summary>Remote-control errors are already plain; everything else goes through the stream's wording.</summary>
    private static string Plain(Exception ex) =>
        (ex is ConsoleCommandException ? ex.Message : PlayerSession.Friendly(ex)).TrimEnd('.') + ".";

    /// <summary>
    /// Card art: the game running now goes on the console that's on (presence is per account, so with several
    /// consoles on we can't tell which; all of them show it). Otherwise the account's last played game.
    /// </summary>
    private void ShowGames()
    {
        var now = _art.Current;
        var last = _art.Items.FirstOrDefault();
        foreach (var c in Consoles)
        {
            if (now is not null && c.IsOn) c.ShowGame(now.TitleId, now.Name, now.Art?.Path, now: true);
            else if (last is not null) c.ShowGame(last.TitleId, last.Name, last.Path, now: false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStream))]
    private void StartStream(ConsoleItemViewModel? console)
    {
        if (console is null) return;
        _settings.Update(s => s with { LastServerId = console.ServerId });
        // The connecting screen opens on the game that's running (or was last played), then moves through the rest.
        Stream.Art = _art.StartingWith(console.GameTitleId);
        Stream.Start(console, _settings.Current.Profile);
    }

    private bool CanStream(ConsoleItemViewModel? console) => !Stream.IsRunning && !Check.IsRunning;

    /// <summary>Connect on launch: stream the last used console if it's there and can be woken.</summary>
    public void StreamLast(string? serverId)
    {
        var c = Consoles.FirstOrDefault(c => c.ServerId == serverId && c.CanWake);
        if (c is not null && StartStreamCommand.CanExecute(c)) StartStreamCommand.Execute(c);
    }

    // ---- Controller layout for the game being played (Now playing header) ----------------------------------
    /// <summary>Open Settings on this game's controller layout (game key, name).</summary>
    public event Action<string, string>? EditControlsRequested;

    /// <summary>The game in the header (cloud: the cloud game; console: what's running on it).</summary>
    private (string Key, string Name)? HeaderGame =>
        Stream.IsCloud
            ? (Stream.ServerId.StartsWith(PlayerHost.CloudPrefix) ? ("cloud:" + Stream.ServerId[PlayerHost.CloudPrefix.Length..], Stream.ConsoleName) : null)
            : ActiveConsole is { HasGame: true } c && c.GameTitleId.Length > 0 ? (c.GameTitleId, c.GameName) : null;

    /// <summary>"Controller: Halo layout" / "Controller: default layout" under the header.</summary>
    public string ControllerLine
    {
        get
        {
            if (HeaderGame is not { } g) return "";
            var p = _settings.Current.ControllerFor(g.Key);
            return p.GameKey.Length > 0 ? $"Controller: {g.Name} layout ({p.Summary})" : $"Controller: default layout ({p.Summary})";
        }
    }
    public bool HasControllerLine => ControllerLine.Length > 0;
    public string EditControlsText => HeaderGame is { } g && _settings.Current.ControllerFor(g.Key).GameKey.Length > 0
        ? "Edit controls" : "Controls for this game";

    [RelayCommand]
    private void EditControls()
    {
        if (HeaderGame is { } g) EditControlsRequested?.Invoke(g.Key, g.Name);
    }

    private void NotifyController()
    {
        OnPropertyChanged(nameof(ControllerLine)); OnPropertyChanged(nameof(HasControllerLine)); OnPropertyChanged(nameof(EditControlsText));
    }

    /// <summary>A shortcut's console: by name or id, else the last used one.</summary>
    public ConsoleItemViewModel? Find(string? nameOrId) =>
        (nameOrId is null ? null : Consoles.FirstOrDefault(c => c.ServerId.Equals(nameOrId, StringComparison.OrdinalIgnoreCase)
                                                             || c.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase)))
        ?? (nameOrId is null ? Consoles.FirstOrDefault(c => c.IsLastUsed) ?? Consoles.FirstOrDefault() : null);

    /// <summary>Command line: --stream [console], optionally --game productId.</summary>
    public async Task<string?> LaunchAsync(LaunchArgs a)
    {
        if (Consoles.Count == 0) await RefreshAsync();
        if (Find(a.Console) is not { } c) return a.Console is null ? "No consoles on this account" : $"No console called \"{a.Console}\"";
        if (a.GameProductId is { } product)
        {
            // Its name and art from the list we already have, if any (else "your game"; the console still starts it).
            var listed = _gamesFor.TryGetValue(c.ServerId, out var gs) ? gs.FirstOrDefault(g => g.ProductId.Equals(product, StringComparison.OrdinalIgnoreCase)) : null;
            var known = _art.Items.FirstOrDefault(i => string.Equals(i.ProductId, product, StringComparison.OrdinalIgnoreCase));
            await PlayOnAsync(c, product, listed?.TitleId ?? known?.TitleId ?? "", listed?.Name ?? known?.Name ?? "your game", known?.Path);
        }
        else if (StartStreamCommand.CanExecute(c)) StartStreamCommand.Execute(c);
        return null;
    }

    /// <summary>Menu button on the controller: stream the first (last used) console.</summary>
    public void StreamDefault()
    {
        var c = Consoles.FirstOrDefault(c => c.CanWake) ?? Consoles.FirstOrDefault();
        if (c is not null && StartStreamCommand.CanExecute(c)) StartStreamCommand.Execute(c);
    }
}
