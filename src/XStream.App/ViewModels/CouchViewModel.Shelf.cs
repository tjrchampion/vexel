using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;

namespace XStream.App.ViewModels;

/// <summary>Favourites, collections and sorting, from a tile's options and the Library.</summary>
public sealed partial class CouchViewModel
{
    private GameShelf Shelf => Home.Shelf;

    public ArtPickerViewModel ArtPicker => _main.ArtPicker;

    public PickViewModel Pick => _main.Pick;

    public DownloadsViewModel Downloads => _main.Downloads;

    private void HookShelf()
    {
        Pick.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PickViewModel.IsOpen)) { OnPropertyChanged(nameof(HasOverlay)); FocusRequested?.Invoke(); } };
        Pick.Picked += () => Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (Pick.IsOpen) FocusRequested?.Invoke(); }, TimeSpan.FromMilliseconds(150)); // once they're there
        Downloads.PropertyChanged += (_, e) => { if (e.PropertyName != nameof(DownloadsViewModel.IsOpen)) return; OnPropertyChanged(nameof(HasOverlay)); FocusRequested?.Invoke(); Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (Downloads.IsOpen) FocusRequested?.Invoke(); }, TimeSpan.FromMilliseconds(150)); };
        ArtPicker.Close = CloseOverlays;
        ArtPicker.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ArtPickerViewModel.IsOpen)) OnPropertyChanged(nameof(HasOverlay));
            if (e.PropertyName is nameof(ArtPickerViewModel.IsOpen) or nameof(ArtPickerViewModel.Loading)) FocusRequested?.Invoke();
        };
        Game.ShowMore = t => { CloseOverlays(); Choose(t.Title, ShelfActions(t).ToList()); };
        Library.ChooseSort = () => Choose("Sort and show", LibraryViewModel.Sorts.Select(s =>
            new CouchAction(s.Name, s.Key == Library.Sort ? "Icon.Check" : s.Icon, () => { CloseOverlays(); Library.SetSort(s.Key); }))
            .Append(new CouchAction(Library.HideOwned ? "Show games that aren't installed" : "Hide games that aren't installed", "Icon.Download", () => { CloseOverlays(); Library.ToggleOwned(); })).ToList());
        Library.ChooseStore = () => Choose("Show games from", Library.Stores().Select(s =>
            new CouchAction(s, s == Library.Store ? "Icon.Check" : "Icon.Tag", () => { CloseOverlays(); Library.SetStore(s); }))
            .Prepend(new CouchAction("All stores", Library.Store is null ? "Icon.Check" : "Icon.Grid", () => { CloseOverlays(); Library.SetStore(null); })).ToList());
        Library.EditCollection = c => Choose(c.Name,
        [
            new("Rename", "Icon.Pencil", () => Ask("Rename " + c.Name, c.Name, name => { if (!Shelf.Rename(c, name)) Consoles.Say("There's already a collection called that."); })),
            new("Delete collection", "Icon.Trash", () => Choose($"Delete {c.Name}?",
            [
                new("Delete it (the games stay)", "Icon.Trash", () => { CloseOverlays(); Shelf.Delete(c); }),
                new("Keep it", "Icon.Close", CloseOverlays),
            ])),
        ]);
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PromptOpen)) { OnPropertyChanged(nameof(HasOverlay)); FocusRequested?.Invoke(); } };
    }

    /// <summary>A short list of choices over everything.</summary>
    private void Choose(string title, IReadOnlyList<CouchAction> list)
    {
        CloseOverlays();
        foreach (var a in list) Options.Add(a);
        OptionsTitle = title;
    }

    /// <summary>What a game can do besides play.</summary>
    private IEnumerable<CouchAction> ShelfActions(HomeTileViewModel t)
    {
        if (!t.Game.App)
        {
            string key = HomeViewModel.ShelfKey(t.Game);
            bool on = Shelf.IsFavourite(key);
            yield return new(on ? "Remove from favourites" : "Add to favourites", "Icon.Star", () => { CloseOverlays(); Shelf.ToggleFavourite(key); });
            yield return new("Collections", "Icon.Folder", () => ChooseCollections(t));
            yield return new("Change artwork", "Icon.Image", () => { CloseOverlays(); ArtPicker.Open(t); });
            if (t.IsLocal) yield return new("Controls", "Icon.Gamepad", () =>
            {
                CloseOverlays();
                _main.Go("Mapping");
                _main.Mapping.SelectKey(t.Game.Key, t.Title);
            });
            if (Home.InstalledFor(t.Title) is { Store: LocalStore.Steam } steam)
                yield return new("Update or manage in Steam", "Icon.Download", () =>
                {
                    CloseOverlays();
                    try { InstalledGames.Start(LocalLaunch.Link("steam://nav/games/details/" + steam.Id["steam:".Length..])); }
                    catch (Exception e) { Consoles.Say($"Couldn't open it: {e.Message}"); }
                });
            if (Home.InstalledFor(t.Title) is { } g && Uninstall.For(g) is { } off)
                yield return new(off.Text, "Icon.Trash", () =>
                {
                    CloseOverlays();
                    try { InstalledGames.Start(off.Launch); }
                    catch (Exception e) { Consoles.Say($"Couldn't open it: {e.Message}"); }
                });
        }
        if (_main.LocalHome.IsAddedGame(t.Game.Key))
            yield return new("Rename", "Icon.Pencil", () => Ask("Rename " + t.Title, t.Title, name => _main.LocalHome.Rename(t.Game.Key, name), ideas: false));
        if (t.CanRemove && t.RemoveCommand is { } remove) yield return new("Remove from Home", "Icon.Close", () => Run(remove, t));
    }

    /// <summary>Every collection, ticked when the game's in it; a press puts it in or takes it out.</summary>
    private void ChooseCollections(HomeTileViewModel t)
    {
        string key = HomeViewModel.ShelfKey(t.Game);
        var list = Shelf.Collections.Select(c => new CouchAction(c.Name, c.Games.Contains(key) ? "Icon.Check" : "Icon.Folder", () => { Shelf.Toggle(c, key); ChooseCollections(t); })).ToList();
        list.Add(new("New collection", "Icon.Add", () => Ask("Name the collection", "", name =>
        {
            if (Shelf.Create(name) is { } c && !c.Games.Contains(key)) Shelf.Toggle(c, key);
            ChooseCollections(t);
        })));
        Choose(t.Title, list);
    }

    // ---- Typing a name, with the on-screen keyboard -----------------------------------------------------------------

    [ObservableProperty] public partial bool PromptOpen { get; set; }
    [ObservableProperty] public partial string PromptTitle { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPromptText))] public partial string PromptText { get; set; } = "";
    public bool HasPromptText => PromptText.Trim().Length > 0;
    /// <summary>Names offered to press instead of typing.</summary>
    [ObservableProperty] public partial IReadOnlyList<string> PromptIdeas { get; set; } = [];
    private Action<string>? _asked;

    private void Ask(string title, string text, Action<string> done, bool ideas = true)
    {
        CloseOverlays();
        _asked = done;
        PromptTitle = title;
        PromptText = text;
        PromptIdeas = !ideas ? [] : new[] { "Playing now", "Up next", "Finished", "With friends", "Short games", "Relaxing" }.Where(i => Shelf.Collection(i) is null).ToList();
        PromptOpen = true;
    }

    [RelayCommand] private void PromptIdea(string? idea) { if (idea is not null) { PromptText = idea; PromptDone(); } }

    [RelayCommand]
    private void PromptDone()
    {
        string text = PromptText.Trim();
        var done = _asked;
        if (text.Length == 0 || done is null) return;
        _asked = null;
        CloseOverlays();
        done(char.ToUpper(text[0], System.Globalization.CultureInfo.CurrentCulture) + text[1..]);
    }

    /// <summary>XSTREAM_DEMO_SHELF (testing).</summary>
    public void DemoShelf(string what)
    {
        var t = Library.Games.FirstOrDefault() ?? Home.JumpBackIn.FirstOrDefault();
        if (t is null) return;
        if (what == "options") ShowOptions(t);
        else if (what == "collections") ChooseCollections(t);
        else if (what == "name") Ask("Name the collection", "Couch co", _ => { });
        else if (what == "sort") Library.PickSortCommand.Execute(null);
        else if (what.StartsWith("filter:", StringComparison.Ordinal)) Library.SetFilterCommand.Execute(Library.Filters.FirstOrDefault(f => f.Title == what[7..]));
        else DemoMore(what, t);
    }

    private void DemoMore(string what, HomeTileViewModel t)
    {
        if (what == "pick") Pick.Open();
        else if (what == "art") ArtPicker.Open(t);
        else if (what.StartsWith("art:", StringComparison.Ordinal)) ArtPicker.Open(Home.Tile(t.Game with { Title = what[4..] }));
    }
}
