using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;

namespace XStream.App.ViewModels;

/// <summary>A filter across the top of the Library: how you can play it, favourites, or a collection of yours.</summary>
public sealed partial class WayFilter(string title, string icon, GameSourceKind? kind, bool favourites = false, ShelfCollection? collection = null, bool roms = false) : ObservableObject
{
    [ObservableProperty] public partial string Title { get; set; } = title;
    public string Icon { get; } = icon;
    public GameSourceKind? Kind { get; } = kind;
    public bool Favourites { get; } = favourites;
    /// <summary>Emulated games.</summary>
    public bool Roms { get; } = roms;
    public ShelfCollection? Collection { get; } = collection;
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>Every game you have, once each, installed or not; filtered by how you can play it, favourites or a collection, and sorted as you like.</summary>
public sealed partial class LibraryViewModel : ObservableObject
{
    private const int Page = 48;
    private readonly HomeViewModel _home;
    private readonly SettingsStore _settings;
    private readonly Func<string, TimeSpan> _played;
    private int _shown = Page;
    private bool _visible;

    /// <summary>The ways to sort: the setting's word, and what it's called.</summary>
    public static readonly IReadOnlyList<(string Key, string Name, string Icon)> Sorts =
        [("name", "A to Z", "Icon.Sort"), ("recent", "Last played", "Icon.History"), ("played", "Most played", "Icon.Clock"), ("new", "Newest first", "Icon.Sparkle")];

    public LibraryViewModel(HomeViewModel home, SettingsStore settings, Func<string, TimeSpan> played)
    {
        _home = home;
        _settings = settings;
        _played = played;
        home.Rebuilt += () => { if (_visible) Fill(); };
        Filters.Add(new WayFilter("All", "Icon.Grid", null) { IsOn = true });
        Filters.Add(new WayFilter("Favourites", "Icon.Star", null, favourites: true));
        foreach (var k in new[] { GameSourceKind.Local, GameSourceKind.Xbox, GameSourceKind.Pc, GameSourceKind.PlayStation, GameSourceKind.XboxCloud, GameSourceKind.Owned })
            Filters.Add(new WayFilter(HomeViewModel.Label(k), HomeViewModel.Icon(k), k));
        Filters.Add(new WayFilter("Retro", "Icon.Cartridge", GameSourceKind.Local, roms: true));
        SyncCollections();
        home.Shelf.Changed += SyncCollections;
        settings.Changed += _ => { OnPropertyChanged(nameof(SortText)); OnPropertyChanged(nameof(SortIcon)); };
    }

    public ObservableCollection<WayFilter> Filters { get; } = [];
    public ObservableCollection<HomeTileViewModel> Games { get; } = [];
    [ObservableProperty] public partial string CountText { get; set; } = "";
    [ObservableProperty] public partial bool HasMore { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial string EmptyText { get; set; } = "";
    /// <summary>A collection is showing: it can be renamed or deleted.</summary>
    [ObservableProperty] public partial bool InCollection { get; set; }

    private WayFilter On => Filters.First(f => f.IsOn);
    public ShelfCollection? CurrentCollection => On.Collection;
    public string Sort => _settings.Current.LibrarySort;
    public string SortText => Sorts.FirstOrDefault(s => s.Key == Sort, Sorts[0]).Name;
    public string SortIcon => Sorts.FirstOrDefault(s => s.Key == Sort, Sorts[0]).Icon;

    /// <summary>Set by the shell: choose how to sort; change the collection that's showing.</summary>
    public Action? ChooseSort { get; set; }
    public Action<ShelfCollection>? EditCollection { get; set; }
    [RelayCommand] private void PickSort() => ChooseSort?.Invoke();
    [RelayCommand] private void Edit() { if (CurrentCollection is { } c) EditCollection?.Invoke(c); }

    public void SetSort(string key)
    {
        _settings.Update(s => s with { LibrarySort = key });
        _shown = Page;
        Fill();
    }

    // ---- By store ----
    /// <summary>The store showing (null: all). Beside whichever filter is on.</summary>
    public string? Store { get; private set; }
    public string StoreText => Store ?? "All stores";
    public bool HasStores => Stores().Count > 0;
    public IReadOnlyList<string> Stores() => _home.Library(null, owned: true, split: true).Select(StoreOf).OfType<string>().Distinct().OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToList();
    public Action? ChooseStore { get; set; }
    [RelayCommand] private void PickStore() => ChooseStore?.Invoke();
    public void SetStore(string? name)
    {
        Store = name;
        OnPropertyChanged(nameof(StoreText));
        _shown = Page;
        Fill();
    }

    /// <summary>Which store a copy of a game is from ("Steam"), from its key; null: not from one on this computer. Public for tests.</summary>
    public static string? StoreOf(HomeGame g)
    {
        if (g.App || g.Source is not (GameSourceKind.Local or GameSourceKind.Owned)) return null;
        return g.Key.Split(':') is [_, var s, ..] ? s switch
        {
            "steam" => "Steam", "epic" => "Epic Games", "gog" => "GOG", "heroic" => "Heroic", "xboxapp" => "Xbox app", "ubisoft" => "Ubisoft Connect",
            "ea" => "EA app", "battlenet" => "Battle.net", "amazon" => "Amazon Games", "rom" => null, _ => "Other",
        } : null;
    }

    public bool HideOwned => _settings.Current.LibraryHideOwned;
    public void ToggleOwned()
    {
        _settings.Update(s => s with { LibraryHideOwned = !s.LibraryHideOwned });
        _shown = Page;
        Fill();
    }

    public void Opened() { _visible = true; Fill(); }

    [RelayCommand]
    private void SetFilter(WayFilter? f)
    {
        if (f is null) return;
        foreach (var x in Filters) x.IsOn = x == f;
        _shown = Page;
        Fill();
        FilterShown?.Invoke(f);
    }
    /// <summary>The view brings its chip into sight.</summary>
    public event Action<WayFilter>? FilterShown;

    /// <summary>Shows a collection (one just made).</summary>
    public void Show(ShelfCollection c) => SetFilter(Filters.FirstOrDefault(f => f.Collection == c));

    /// <summary>LT / RT: the filter before or after.</summary>
    public void NextFilter(int delta)
    {
        int at = Filters.ToList().FindIndex(f => f.IsOn);
        SetFilter(Filters[(at + delta + Filters.Count) % Filters.Count]);
    }

    [RelayCommand] private void More() { _shown += Page; Fill(); }

    /// <summary>A filter for each collection, after the others.</summary>
    private void SyncCollections()
    {
        var want = _home.Shelf.Collections;
        foreach (var f in Filters.Where(f => f.Collection is not null && !want.Contains(f.Collection)).ToList())
        {
            Filters.Remove(f);
            if (f.IsOn) Filters[0].IsOn = true;
        }
        foreach (var c in want)
            if (Filters.FirstOrDefault(f => f.Collection == c) is { } there) there.Title = c.Name;
            else Filters.Add(new WayFilter(c.Name, "Icon.Folder", null, collection: c));
        if (_visible) Fill();
    }

    private void Fill()
    {
        var f = On;
        if (Store is not null && !Stores().Contains(Store)) { Store = null; OnPropertyChanged(nameof(StoreText)); }
        OnPropertyChanged(nameof(HasStores));
        Func<HomeGame, bool>? from = Store is { } store ? g => StoreOf(g) == store : null;
        IEnumerable<HomeGame> games = f.Favourites || f.Collection is not null ? _home.Library(null, owned: true, only: from) : _home.Library(f.Kind, owned: f.Kind is null && !HideOwned, only: from);
        if (f.Roms) games = games.Where(g => g.Key.StartsWith("local:rom:", StringComparison.Ordinal));
        if (f.Favourites) games = games.Where(g => _home.Shelf.IsFavourite(HomeViewModel.ShelfKey(g)));
        if (f.Collection is { } c) games = games.Where(g => c.Games.Contains(HomeViewModel.ShelfKey(g)));
        var all = GameShelf.Sorted(games, Sort, g => g.Title, _home.WhenAnywhere, g => _played(g.Title), g => _home.Shelf.FirstSeen(HomeViewModel.ShelfKey(g))).ToList();
        HomeViewModel.Sync(Games, all.Take(_shown).Select(_home.Tile).ToList());
        HasMore = all.Count > _shown;
        IsEmpty = all.Count == 0;
        InCollection = f.Collection is not null;
        EmptyText = Store is not null ? $"Nothing from {Store} here." : f.Favourites ? "No favourites yet. Press X on a game (or right-click it) and choose Add to favourites."
            : f.Collection is not null ? "Nothing in this collection yet. Press X on a game (or right-click it) and choose Collections."
            : f.Roms ? "Emulated games show here. Add your folders of games in Settings › Vexel › Emulators; EmuDeck's, RetroDECK's and RetroBat's are found by themselves."
            : f.Kind == GameSourceKind.Owned ? "Games you own but haven't installed show here, from the stores on this computer that keep a list: Steam, Epic Games, GOG Galaxy, Heroic and Amazon Games."
            : "Nothing here yet. Connect an account or set up a device from the menu.";
        CountText = all.Count == 1 ? "1 game" : $"{all.Count} games";
    }
}
