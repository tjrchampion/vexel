using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.ViewModels.Home;
using XStream.Core.Local;

namespace XStream.App.ViewModels;

/// <summary>One suggestion: the game's tile, and why.</summary>
public sealed partial class PickItem(HomeTileViewModel tile, string reason, bool first) : ObservableObject
{
    public HomeTileViewModel Tile { get; } = tile;
    public string Reason { get; } = reason;
    public bool IsFirst { get; } = first;
}

public sealed partial class MoodItem(string title, PlayMood mood) : ObservableObject
{
    public string Title { get; } = title;
    public PlayMood Mood { get; } = mood;
    [ObservableProperty] public partial bool IsOn { get; set; }
}

/// <summary>"What should I play?": three of your own games, and why each. See <see cref="WhatToPlay"/>.</summary>
public sealed partial class PickViewModel : ObservableObject
{
    private readonly HomeViewModel _home;
    private readonly Func<string, TimeSpan> _played;
    private readonly Igdb _igdb;
    private readonly HashSet<string> _seen = [];
    private int _version;

    public PickViewModel(HomeViewModel home, Func<string, TimeSpan> played, Igdb igdb)
    {
        (_home, _played, _igdb) = (home, played, igdb);
        foreach (var (t, m) in new[] { ("Anything", PlayMood.Anything), ("Carry on", PlayMood.CarryOn), ("Something new", PlayMood.New), ("An old favourite", PlayMood.OldFavourite), ("Short", PlayMood.Short) })
            Moods.Add(new MoodItem(t, m) { IsOn = m == PlayMood.Anything });
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }
    public ObservableCollection<MoodItem> Moods { get; } = [];
    public ObservableCollection<PickItem> Picks { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))] public partial string Message { get; set; } = "";
    public bool HasMessage => Message.Length > 0;
    /// <summary>New picks: the controller lands on the first.</summary>
    public event Action? Picked;

    public void Open() { IsOpen = true; _seen.Clear(); Pick(); }

    [RelayCommand]
    private void SetMood(MoodItem? m)
    {
        if (m is null) return;
        foreach (var x in Moods) x.IsOn = x == m;
        _seen.Clear();
        Pick();
    }

    [RelayCommand] private void Again() => Pick();

    private void Pick()
    {
        int v = ++_version;
        var mood = Moods.First(m => m.IsOn).Mood;
        var games = _home.Library(null, owned: mood is PlayMood.New or PlayMood.Short).Where(g => g.Ready && !g.Preview).ToList();
        var byKey = games.GroupBy(HomeViewModel.ShelfKey).ToDictionary(x => x.Key, x => x.First());
        var now = DateTimeOffset.Now;
        // The cloud's whole catalogue isn't yours to finish: only what you've played there, or marked a favourite.
        var candidates = byKey.Where(p => p.Value.Source != GameSourceKind.XboxCloud || _home.WhenAnywhere(p.Value) is not null || _home.Shelf.IsFavourite(p.Key))
            .Select(p => new PlayCandidate(p.Key, p.Value.Title, _home.WhenAnywhere(p.Value), _played(p.Value.Title), _home.Shelf.IsFavourite(p.Key),
                p.Value.Source == GameSourceKind.Local, _igdb.Known(p.Value.Title)));
        var picks = WhatToPlay.Pick(candidates, mood, now, Random.Shared, _seen);
        foreach (var p in picks) _seen.Add(p.Game.Key);
        Picks.Clear();
        for (int i = 0; i < picks.Count; i++) Picks.Add(new PickItem(_home.Tile(byKey[picks[i].Game.Key]), picks[i].Reason, i == 0));
        Message = picks.Count > 0 ? "" : mood switch
        {
            PlayMood.CarryOn => "Nothing you've played in the last three months.",
            PlayMood.New => "You've started everything here.",
            PlayMood.OldFavourite => "Nothing you've played a lot and left for a while.",
            PlayMood.Short => _igdb.On ? "No short games known yet. Vexel learns how long games take as it suggests them." : "Short games need IGDB's times: add your free key in Settings › System › Optional services.",
            _ => "No games here yet.",
        };
        Picked?.Invoke();
        if (_igdb.On) _ = LearnAsync(v, candidates.Where(c => c.Hours is null).OrderByDescending(c => picks.Any(p => p.Game.Key == c.Key)).Take(8).ToList());
    }

    /// <summary>Learns a few games' lengths each time, so "Short" has something to go on.</summary>
    private async Task LearnAsync(int v, IReadOnlyList<PlayCandidate> games)
    {
        foreach (var g in games) { if (v != _version || !IsOpen) return; await _igdb.HoursAsync(g.Title); }
    }
}
