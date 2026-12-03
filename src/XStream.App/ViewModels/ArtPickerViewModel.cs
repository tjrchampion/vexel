using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;

namespace XStream.App.ViewModels;

/// <summary>A picture to choose.</summary>
public sealed partial class ArtChoiceViewModel(ArtChoice choice) : ObservableObject
{
    public ArtChoice Choice { get; } = choice;
    public string Source => Choice.Source;
    public byte[]? Bytes { get; set; }
    [ObservableProperty] public partial Bitmap? Picture { get; set; }
}

/// <summary>"Change artwork": pictures from Steam (and SteamGridDB, with your key), one of your own, or the store's again.</summary>
public sealed partial class ArtPickerViewModel(GameShelf shelf, RemoteArt art) : ObservableObject
{
    private int _version;
    private string _key = "";

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial bool Loading { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))] public partial string Message { get; set; } = "";
    public bool HasMessage => Message.Length > 0;
    [ObservableProperty] public partial bool HasChosen { get; set; }
    public ObservableCollection<ArtChoiceViewModel> Choices { get; } = [];
    public Func<IStorageProvider?>? Storage { get; set; }
    public Action? Close { get; set; }

    public async void Open(HomeTileViewModel t)
    {
        int v = ++_version;
        _key = HomeViewModel.ShelfKey(t.Game);
        Title = t.Title;
        Message = "";
        HasChosen = shelf.Art(_key) is not null;
        Choices.Clear();
        Loading = true;
        IsOpen = true;
        var found = await art.ChoicesAsync(t.Title);
        if (v != _version) return;
        // Shown as each arrives; ones that aren't there (Steam doesn't have every size for every game) never show.
        using var few = new SemaphoreSlim(4);
        await Task.WhenAll(found.Select(async c =>
        {
            await few.WaitAsync();
            try
            {
                if (v != _version || await art.BytesAsync(c.Thumb ?? c.Url) is not { } b || GameShelf.ImageKind(b) is null) return;
                var bmp = await Task.Run(() => { using var m = new MemoryStream(b); return Bitmap.DecodeToWidth(m, 480); });
                if (v != _version) { bmp.Dispose(); return; }
                Choices.Add(new ArtChoiceViewModel(c) { Bytes = c.Thumb is null ? b : null, Picture = bmp });
            }
            catch (Exception e) when (e is not OutOfMemoryException) { }
            finally { few.Release(); }
        }));
        if (v != _version) return;
        Loading = false;
        if (Choices.Count == 0) Message = "No pictures found for this game. You can choose one of your own.";
    }

    [RelayCommand]
    private async Task Pick(ArtChoiceViewModel? c)
    {
        if (c is null) return;
        int v = _version;
        try
        {
            var b = c.Bytes ?? await art.BytesAsync(c.Choice.Url);
            if (v != _version) return;
            if (b is null) { Message = "Couldn't download that picture."; return; }
            Keep(b);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { if (v == _version) Message = "Couldn't download that picture."; }
    }

    [RelayCommand]
    private async Task FromFile()
    {
        if (Storage?.Invoke() is not { } s) return;
        var files = await s.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "A picture for " + Title,
            FileTypeFilter = [new FilePickerFileType("Pictures") { Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"], MimeTypes = ["image/*"], AppleUniformTypeIdentifiers = ["public.image"] }],
        });
        if (files.Count == 0) return;
        try
        {
            await using var f = await files[0].OpenReadAsync();
            using var m = new MemoryStream();
            await f.CopyToAsync(m);
            Keep(m.ToArray());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Message = "Couldn't read that file."; }
    }

    private void Keep(byte[] b)
    {
        if (shelf.SetArt(_key, b) is { } why) { Message = why; return; }
        Close?.Invoke();
    }

    [RelayCommand] private void Reset() { shelf.ClearArt(_key); Close?.Invoke(); }

    partial void OnIsOpenChanged(bool value)
    {
        if (value) return;
        _version++;
        foreach (var c in Choices) c.Picture?.Dispose();
        Choices.Clear();
    }
}
