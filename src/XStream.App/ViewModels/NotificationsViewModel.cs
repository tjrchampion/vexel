using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Config;

namespace XStream.App.ViewModels;

/// <summary>One thing in the notifications panel. A press opens it; invites can be accepted or turned down there too.</summary>
public sealed class Notification(string key, string icon, string title, string detail, Action open, string? accept = null, Action? onAccept = null, string decline = "", Action? onDecline = null, string stamp = "")
{
    public string Key { get; } = key;
    /// <summary>What's remembered about it once it's been seen or put away (a newer message from the same friend is a new one).</summary>
    internal string Memory { get; } = key + "|" + stamp;
    public string Icon { get; } = icon;
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public DateTimeOffset At { get; } = DateTimeOffset.Now;
    public string When => CouchViewModel.Ago(At);
    public string AcceptText { get; } = accept ?? "Open";
    public string DeclineText { get; } = decline.Length > 0 ? decline : "Dismiss";
    internal Action Accept { get; } = onAccept ?? open;
    internal Action? Decline { get; } = onDecline;
    /// <summary>It waits for an answer (an invite): it doesn't count as seen just because the panel was opened.</summary>
    public bool IsInvite => onAccept is not null;
}

/// <summary>
/// The bell in the top bar: party and stream invites, friend requests, Xbox messages and game invites, new games and
/// updates, newest first. Kept only while Vexel runs. New ones also show for a few seconds where you are: in Vexel, over
/// a game, or over a stream.
/// </summary>
public sealed partial class NotificationsViewModel : ObservableObject
{
    private const int Most = 40;
    private readonly MainViewModel _main;
    private readonly Dictionary<string, DateTimeOffset> _messages = [];
    private readonly HashSet<string> _xboxInvites = [];
    private readonly SeenStore _seen = new(Demoing ? Path.Combine(Path.GetTempPath(), $"vexel-seen-{Environment.ProcessId}.json") : null);
    private static bool Demoing => Environment.GetEnvironmentVariable("XSTREAM_DEMO_COUCH") is { Length: > 0 };
    private static readonly TimeSpan AskAgain = TimeSpan.FromDays(7);
    private bool _inboxSeen;
    private int _toastVersion;

    public NotificationsViewModel(MainViewModel main)
    {
        _main = main;
        OverGames = main.Settings.Current.NotifyOverGames;
        main.Party.Invites.CollectionChanged += (_, _) => SyncParty();
        main.Friends.InboxShown += SyncXbox;
        main.Friends.Invites.CollectionChanged += (_, _) => { if (main.Friends.Invites.Count == 0) foreach (var i in Items.Where(i => i.Key.StartsWith("xinvite:", StringComparison.Ordinal)).ToList()) Remove(i); };
        main.LocalHome.NewGames += games =>
        {
            if (games.Count is 0 or > 10) return; // a drive or launcher came back: not new games
            foreach (var g in games) Add(new("game:" + g.Id, "Icon.Grid", g.Title, "Installed and ready to play", () => main.Go("Library"), stamp: Day), quiet: true);
        };
        main.Downloads.Finished += (g, update) =>
        {
            void Play() { if (main.Home.Find(g.Title, 1).FirstOrDefault() is { } t) main.Home.ShowDetails?.Invoke(t); else main.Go("Library"); }
            Add(new("game:" + g.Id, "Icon.Download", g.Title, update ? "Updated and ready to play" : "Installed and ready to play", Play, "Open", stamp: Day), quiet: update);
        };
        main.Store.PriceDropped = (g, d) => Add(new("price:" + g.Id, "Icon.Tag", g.Title, $"{XStream.Core.Market.Money.Format(d.Price)} at {d.Shop.Name}, {d.Cut}% off",
            () => { main.Go("Store"); main.Store.OpenWished(g); }, "See prices", stamp: d.Price.ToString() ?? ""));
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.UpdateText) && main.UpdateText.Length > 0)
                Add(new("update", "Icon.Rocket", main.UpdateText, "Restart Vexel to install it", () => main.RestartToUpdateCommand.Execute(null), "Restart now", stamp: main.UpdateText), quiet: true);
        };
        SyncParty();
    }

    /// <summary>Invites first, then newest first.</summary>
    public ObservableCollection<Notification> Items { get; } = [];
    public bool HasItems => Items.Count > 0;
    public bool IsEmpty => Items.Count == 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUnread), nameof(UnreadText))] public partial int Unread { get; set; }
    public bool HasUnread => Unread > 0;
    public string UnreadText => Unread > 9 ? "9+" : Unread.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private readonly HashSet<Notification> _unseen = [];

    /// <summary>The one passing by now, in Vexel's own window.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasToast))] public partial Notification? Toast { get; set; }
    public bool HasToast => Toast is not null;
    /// <summary>Also over games and streams.</summary>
    [ObservableProperty] public partial bool OverGames { get; set; }
    partial void OnOverGamesChanged(bool value) => _main.Settings.Update(s => s with { NotifyOverGames = value });
    /// <summary>Shows one over the game in front, if there is one (set by the app): true if it did.</summary>
    public Func<Notification, bool>? ShowOverGame { get; set; }
    /// <summary>Something's been chosen: the panel closes.</summary>
    public event Action? Chosen;

    public void Add(Notification n, bool quiet = false)
    {
        // Put away before (perhaps before a restart): it stays away. A friend request may ask again in a week.
        var was = _seen.Of(n.Memory, n.Key.StartsWith("request:", StringComparison.Ordinal) ? AskAgain : null);
        if (was == SeenStore.State.Gone) return;
        foreach (var old in Items.Where(i => i.Key == n.Key).ToList()) Remove(old);
        Items.Insert(n.IsInvite ? 0 : Items.Count(i => i.IsInvite), n); // invites stay on top
        while (Items.Count > Most) Remove(Items.LastOrDefault(i => !i.IsInvite && i != n) ?? Items[^1]);
        if (was == SeenStore.State.New || n.IsInvite) _unseen.Add(n);
        Count();
        if (quiet || was == SeenStore.State.Seen) return;
        XStream.Core.Audio.UiSounds.Play(XStream.Core.Audio.UiSound.Notify);
        if (OverGames && ShowOverGame?.Invoke(n) == true) return;
        ShowToast(n);
    }

    private async void ShowToast(Notification n)
    {
        int v = ++_toastVersion;
        Toast = n;
        await Task.Delay(6000);
        if (v == _toastVersion) Toast = null;
    }

    /// <summary>Put away from somewhere else.</summary>
    public void Put(string key, string stamp) { _seen.Set(SeenStore.State.Gone, key + "|" + stamp); Remove(key); }
    public void Remove(string key) { if (Items.FirstOrDefault(i => i.Key == key) is { } n) Remove(n); }

    private void Remove(Notification n)
    {
        Items.Remove(n);
        _unseen.Remove(n);
        if (Toast == n) Toast = null;
        Count();
    }

    private void Count()
    {
        Unread = _unseen.Count;
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>The panel closed: everything in it has been seen. Invites keep the bell lit until they're answered.</summary>
    public void Seen() { Toast = null; _seen.Set(SeenStore.State.Seen, Items.Where(n => !n.IsInvite).Select(n => n.Memory)); _unseen.RemoveWhere(n => !n.IsInvite); Count(); }

    [RelayCommand]
    private void Accept(Notification? n)
    {
        if (n is null) return;
        _seen.Set(SeenStore.State.Gone, n.Memory);
        Remove(n);
        Chosen?.Invoke();
        n.Accept();
    }

    [RelayCommand] private void Decline(Notification? n) { if (n is null) return; _seen.Set(SeenStore.State.Gone, n.Memory); Remove(n); n.Decline?.Invoke(); }

    [RelayCommand]
    private void Clear() { _seen.Set(SeenStore.State.Gone, Items.Where(i => !i.IsInvite).Select(i => i.Memory)); foreach (var n in Items.Where(i => !i.IsInvite).ToList()) Remove(n); }

    // ---- Where they come from ----

    // Installed (or updated) again another day is news again.
    private static string Day => DateTime.Today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    private static string KeyOf(PartyInvite i) => (i.IsRequest ? "request:" : i.Voice ? "party:" : "stream:") + i.From + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(i.Code)), 0, 8); // the same after a restart

    private void SyncParty()
    {
        var party = _main.Party;
        var want = party.Invites.ToList();
        foreach (var gone in Items.Where(n => n.Key.Split(':')[0] is "request" or "party" or "stream" && want.All(i => KeyOf(i) != n.Key)).ToList()) Remove(gone);
        foreach (var i in Enumerable.Reverse(want).Where(i => Items.All(n => n.Key != KeyOf(i))))
            Add(new(KeyOf(i), i.Icon, i.Title, i.Detail, () => OpenFriends("Vexel"), i.AcceptText,
                () => { if (!i.IsRequest && !i.Voice && _main.Stream.IsRunning) OpenFriends("Vexel"); party.AcceptCommand.Execute(i); },
                i.IsRequest ? "Not now" : "Decline", () => party.DeclineCommand.Execute(i)));
    }

    private void SyncXbox()
    {
        var f = _main.Friends;
        foreach (var gone in Items.Where(n => n.Key.StartsWith("xinvite:", StringComparison.Ordinal) && f.Invites.All(i => "xinvite:" + i.Id != n.Key)
                                              || n.Key.StartsWith("msg:", StringComparison.Ordinal) && f.Conversations.All(c => "msg:" + c.Xuid != n.Key || !c.Unread)).ToList()) Remove(gone);
        foreach (var i in f.Invites.Where(i => _xboxInvites.Add(i.Id)).ToList())
            Add(new("xinvite:" + i.Id, "Icon.Xbox", i.Text, "Xbox game invite: accept it on your console", () => OpenFriends("Messages"), "Open", null, "Dismiss", () => f.DismissInviteCommand.Execute(i)), quiet: !_inboxSeen);
        foreach (var c in f.Conversations.Where(c => c.Unread).ToList())
        {
            if (_messages.TryGetValue(c.Xuid, out var at) && at >= c.Thread.At) continue;
            _messages[c.Xuid] = c.Thread.At;
            Add(new("msg:" + c.Xuid, "Icon.Message", c.Name, c.Preview, () => { OpenFriends("Messages"); f.OpenConversationCommand.Execute(c); }, stamp: c.Thread.At.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)), quiet: !_inboxSeen);
        }
        _inboxSeen = true; // what was waiting when Vexel opened is listed without a fuss
    }

    private void OpenFriends(string tab) { _main.Go("Friends"); _main.Friends.Tab = tab; }

    /// <summary>Disconnected from Xbox: its messages go too.</summary>
    public void ForgetXbox()
    {
        foreach (var n in Items.Where(n => n.Key.StartsWith("xinvite:", StringComparison.Ordinal) || n.Key.StartsWith("msg:", StringComparison.Ordinal)).ToList()) Remove(n);
        _messages.Clear(); _xboxInvites.Clear();
        _inboxSeen = false;
    }

    /// <summary>XSTREAM_DEMO_COUCH=notify (testing): samples.</summary>
    public void Demo()
    {
        Add(new("update", "Icon.Rocket", "Vexel 0.14.0 is ready", "Restart Vexel to install it", () => { }, "Restart now"), quiet: true);
        Add(new("game:x", "Icon.Grid", "Skyline Rally", "Installed and ready to play", () => { }), quiet: true);
        Add(new("msg:x", "Icon.Message", "Moonbeam42", "you on tonight?", () => { }), quiet: true);
    }
}
