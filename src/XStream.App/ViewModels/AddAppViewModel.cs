using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;
using XStream.Core.Xbox;

namespace XStream.App.ViewModels;

/// <summary>One app in "Add an app": its name, icon (loaded after the list shows) and whether it's on Home already.</summary>
public sealed partial class AddAppItemViewModel(InstalledGame app, bool added, bool hidden) : ObservableObject
{
    public InstalledGame App { get; } = app;
    public string Title => App.Title;
    /// <summary>A found game you took off Home: "Show again" puts it back.</summary>
    public bool IsHidden { get; } = hidden;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActionText))] public partial bool Added { get; set; } = added;
    public string ActionText => Added ? "Added" : IsHidden ? "Show again" : "Add";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIcon))] public partial Bitmap? Icon { get; set; }
    public bool HasIcon => Icon is not null;
}

/// <summary>
/// "Add an app": every app on this computer (Discord, Spotify, a browser, an emulator…) to put on Home in the Apps row,
/// searchable, plus "Browse…" for a program that isn't listed and the games you've hidden. Over everything; B closes.
/// </summary>
public sealed partial class AddAppViewModel : ObservableObject
{
    private readonly LocalHomeSource _local;
    private readonly string _iconCache = Path.Combine(XStream.Core.Config.AppPaths.Root, "local-art");
    private List<AddAppItemViewModel> _all = [];
    private int _version;

    public AddAppViewModel(LocalHomeSource local) => _local = local;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial bool Loading { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    partial void OnSearchChanged(string value) => Filter();
    public ObservableCollection<AddAppItemViewModel> Apps { get; } = [];
    public ObservableCollection<AddAppItemViewModel> Hidden { get; } = [];
    public bool HasHidden => Hidden.Count > 0;
    [ObservableProperty] public partial string? Message { get; set; }

    /// <summary>Set by the window: the file picker to browse with.</summary>
    public Func<IStorageProvider?>? Storage { get; set; }

    public async void Open()
    {
        Search = "";
        Message = null;
        Keyboard = Controllers?.Invoke() == true || XStream.Core.Handheld.HandheldDevice.Current is not null;
        IsOpen = true;
        Loading = true;
        int v = ++_version;
        Hidden.Clear();
        foreach (var g in _local.HiddenGames) Hidden.Add(new AddAppItemViewModel(g, added: false, hidden: true));
        OnPropertyChanged(nameof(HasHidden));
        var list = await Task.Run(AppCatalog.List);
        if (v != _version) return;
        _all = list.Select(a => new AddAppItemViewModel(a, _local.IsAdded(a.Id), hidden: false)).ToList();
        Loading = false;
        Filter();
        _ = LoadIconsAsync(_all, v);
    }

    private void Filter()
    {
        string q = Search.Trim();
        var want = _all.Where(a => GameLibrary.Matches(a.Title, q)).ToList();
        Apps.Clear();
        foreach (var a in want) Apps.Add(a);
    }

    /// <summary>Icons a few at a time in the background (a Mac app's is converted once, then cached).</summary>
    private async Task LoadIconsAsync(List<AddAppItemViewModel> items, int v)
    {
        foreach (var item in items)
        {
            if (v != _version || !IsOpen) return;
            var bmp = await Task.Run(() =>
            {
                try
                {
                    if (Services.AppIcons.For(item.App, _iconCache) is not { } path) return null;
                    using var f = File.OpenRead(path);
                    return Bitmap.DecodeToWidth(f, 64);
                }
                catch { return null; }
            });
            if (bmp is not null) Dispatcher.UIThread.Post(() => item.Icon = bmp);
        }
    }

    [RelayCommand]
    private void Pick(AddAppItemViewModel? item)
    {
        if (item is null || item.Added) return;
        if (item.IsHidden)
        {
            _local.Unhide(item.App.Id);
            Hidden.Remove(item);
            OnPropertyChanged(nameof(HasHidden));
            Message = $"{item.Title} is back on Home.";
            return;
        }
        var app = item.App;
        AddNow(app);
        item.Added = true;
    }

    [RelayCommand]
    private async Task Browse()
    {
        if (Storage?.Invoke() is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Games ? "Choose a game's program" : "Choose an app", AllowMultiple = false });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        if (AppCatalog.FromPath(path) is not { } app) { Message = $"Vexel can't start {Path.GetFileName(path)}."; return; }
        AddNow(Games ? app with { Title = AppCatalog.GameTitle(app.Title) } : app);
    }

    /// <summary>A game goes with your games, gets artwork and its own settings; an app goes in the Apps row.</summary>
    private void AddNow(InstalledGame app)
    {
        if (Games)
        {
            string? dir = app.Launch.File is { } f && Path.IsPathFullyQualified(f) && Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".appimage" or "" ? Path.GetDirectoryName(app.Launch.File) : app.Launch.Args is [var bundle] && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? bundle : null;
            app = app with { AddedGame = true, InstallDir = dir is { Length: > 8 } ? dir : null };
        }
        else if (app.ArtPath is null && Services.AppIcons.For(app, _iconCache) is { } icon) app = app with { ArtPath = icon };
        _local.Add(app);
        Message = Games ? $"Added {app.Title} to your games. Press X on it to rename it or change its picture." : $"Added {app.Title} to Home.";
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsApps), nameof(Hint))] public partial bool Games { get; set; } = true;
    public bool IsApps => !Games;
    public string Hint => Games ? "Pick the game from your programs, or browse for it. Games from your stores are found by themselves." : "Put Discord, Spotify, a browser or any other app on Home, next to your games.";
    [RelayCommand] private void ShowGames() => Games = true;
    [RelayCommand] private void ShowApps() => Games = false;

    /// <summary>Set by the shell: adds a folder of games for emulators.</summary>
    public Func<Task>? AddFolder { get; set; }
    [RelayCommand] private async Task AddRoms() { if (AddFolder is { } add) await add(); }

    // ---- Typing without a keyboard ----
    /// <summary>Set by the shell: a controller's connected, so the keyboard's shown from the start.</summary>
    public Func<bool>? Controllers { get; set; }
    [ObservableProperty] public partial bool Keyboard { get; set; }
    [RelayCommand] private void ToggleKeyboard() => Keyboard = !Keyboard;
    public IReadOnlyList<string> Letters { get; } = [.. "QWERTYUIOPASDFGHJKLZXCVBNM".Select(c => c.ToString())];
    [RelayCommand] private void Type(string? key) { if (key is { Length: > 0 } && Search.Length < 40) Search += key.ToLowerInvariant(); }
    [RelayCommand] private void Space() { if (Search.Length > 0) Search += " "; }
    [RelayCommand] private void Backspace() { if (Search.Length > 0) Search = Search[..^1]; }

    [RelayCommand] public void Close() { IsOpen = false; _version++; }
}
