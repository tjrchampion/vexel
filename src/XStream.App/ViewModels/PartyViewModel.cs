using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Party;
using XStream.Core.Security;

namespace XStream.App.ViewModels;

/// <summary>A Vexel friend.</summary>
public sealed partial class PartyFriendRow(string id) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Initial))] public partial string Name { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] public partial bool Online { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] public partial bool Accepted { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] public partial bool Invited { get; set; }
    public string Title => Name.Length > 0 ? Name : PartyIdentity.Pretty(Id)[..13] + "…";
    /// <summary>Asked to your voice party, a moment ago.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PartyText), nameof(CanParty))] public partial bool PartyInvited { get; set; }
    public string PartyText => PartyInvited ? "Invited" : "Invite";
    public bool CanParty => !PartyInvited;
    public string Initial => Title[..1].ToUpperInvariant();
    public string Status => Invited ? "Invited" : Online ? "Online" : Accepted ? "Offline" : "Waiting for them to add you";
}

/// <summary>An invite to a friend's stream or voice party, or (no code) a request to be friends.</summary>
public sealed record PartyInvite(string From, string Title, string Detail, string Code, bool Voice = false)
{
    public bool IsRequest => Code.Length == 0;
    public string AcceptText => IsRequest ? "Accept" : "Join";
    public string Icon => IsRequest ? "Icon.Friends" : Voice ? "Icon.Mic" : "Icon.Together";
}

/// <summary>
/// Vexel friends: add each other's codes, see who's online, and invite them to your stream with nothing to copy. Off until
/// you turn it on; nothing connects to the server before that. See <see cref="PartyClient"/>.
/// </summary>
public sealed partial class PartyViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    /// <summary>The button that mutes or talks (also in Settings).</summary>
    public MicButtonViewModel MicButton { get; }
    private readonly StreamViewModel _stream;
    private readonly Action<string> _say;
    private readonly ISecretStore _secrets = SecretStore.Default;
    private readonly PartyFriends _friends;
    private PartyClient? _client;
    private PartyIdentity? _me;
    private volatile string[] _allowed = [];
    private readonly HashSet<string> _toInvite = [];
    private readonly Dictionary<string, DateTime> _invited = [];
    private string? _joinedFrom;

    public PartyViewModel(SettingsStore settings, StreamViewModel stream, Action<string> say)
    {
        _settings = settings;
        MicButton = new MicButtonViewModel(settings);
        _stream = stream;
        _say = say;
        _friends = new PartyFriends(Path.Combine(XStream.Core.Config.AppPaths.Root, "party-friends.bin"), _secrets);
        Name = settings.Current.TogetherName;
        Hidden = settings.Current.PartyHidden;
        Sync();
        stream.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(StreamViewModel.Together)) { SendWaitingInvites(); OnPropertyChanged(nameof(CanInvite)); }
            if (e.PropertyName == nameof(StreamViewModel.ReplyCode) && stream.ReplyCode.Length > 0 && _joinedFrom is { } host)
                _ = _client?.SendAsync(host, new PartyMessage("reply", MyName, stream.ReplyCode));
            if (e.PropertyName == nameof(StreamViewModel.IsRunning) && !stream.IsRunning) { _joinedFrom = null; foreach (var f in Friends) f.Invited = false; }
        };
        if (settings.Current.PartyOn && Server is not null && !InDemo) Connect();
    }

    private static bool InDemo => Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal));
    private Uri? Server => PartyClient.ParseServer(Environment.GetEnvironmentVariable("VEXEL_PARTY_SERVER") is { Length: > 0 } e ? e
        : _settings.Current.PartyServer is { Length: > 0 } mine ? mine : BuiltInServer);
    private const string BuiltInServer = "wss://party.repulsegame.com";

    /// <summary>There's a server to use (one's set in Settings, or built in).</summary>
    public bool Available => Server is not null || InDemo;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsOff))] public partial bool IsOn { get; set; }
    public bool IsOff => !IsOn;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText))] public partial bool Connected { get; set; }
    public string StateText => Connected ? Hidden ? "Appearing offline" : "Online" : "Connecting…";
    [ObservableProperty] public partial string MyCode { get; set; } = "";
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StateText))] public partial bool Hidden { get; set; }
    [ObservableProperty] public partial string AddCode { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNote))] public partial string Note { get; set; } = "";
    public bool HasNote => Note.Length > 0;
    public ObservableCollection<PartyFriendRow> Friends { get; } = [];
    public ObservableCollection<PartyInvite> Invites { get; } = [];
    public bool HasFriends => Friends.Count > 0;
    public bool HasInvites => Invites.Count > 0;
    /// <summary>A stream that can be shared is running.</summary>
    public bool CanInvite => _stream.CanShare;
    private string MyName => PartyClient.Clean(Name, 24) is { Length: > 0 } n ? n : "Player";

    partial void OnNameChanged(string value) { _settings.Update(s => s with { TogetherName = PartyClient.Clean(value, 24) }); OnPropertyChanged(nameof(SeenAs)); OnPropertyChanged(nameof(CanUseGamertag)); }
    /// <summary>How you show to friends here: the name you typed, never anything from an account unless you press the button.</summary>
    public string SeenAs => "Friends see you as " + MyName;
    /// <summary>Set by the shell: your Xbox name, if one's connected.</summary>
    public Func<string?>? Gamertag { get; set; }
    public bool CanUseGamertag => Gamertag?.Invoke() is { Length: > 0 } g && PartyClient.Clean(g, 24) != Name;
    public void GamertagKnown() => OnPropertyChanged(nameof(CanUseGamertag));
    [RelayCommand] private void UseGamertag() { if (Gamertag?.Invoke() is { Length: > 0 } g) Name = PartyClient.Clean(g, 24); }
    partial void OnHiddenChanged(bool value) { _settings.Update(s => s with { PartyHidden = value }); Allow(); _ = _client?.FriendsChangedAsync(); }

    [RelayCommand]
    private void TurnOn()
    {
        if (Server is null) return;
        _settings.Update(s => s with { PartyOn = true });
        Connect();
    }

    [RelayCommand]
    private void TurnOff()
    {
        _settings.Update(s => s with { PartyOn = false });
        LeaveParty();
        Disconnect();
    }

    /// <summary>Delete my data: the keys, the friend list, the blocks. (The server has nothing to delete.)</summary>
    [RelayCommand]
    private void DeleteData()
    {
        if (Note != SureDelete) { Note = SureDelete; return; }
        TurnOff();
        _friends.DeleteAll();
        Invites.Clear();
        MyCode = "";
        Sync();
        Note = "Deleted. Your old friend code no longer works.";
    }
    private const string SureDelete = "Press again to delete your friend code and friends list. This can't be undone.";

    private void Connect()
    {
        if (_client is not null || Server is not { } server) return;
        try
        {
            _me = PartyIdentity.Import(_secrets.Get(PartyIdentity.SecretKey));
            if (_me is null) { _me = PartyIdentity.New(); _secrets.Set(PartyIdentity.SecretKey, _me.Export()); }
        }
        catch (Exception e) { Note = "Couldn't keep your key on this device: " + e.Message; return; }
        MyCode = PartyIdentity.Pretty(_me.Id);
        Allow();
        var c = _client = new PartyClient(server, _me, () => _allowed, StreamLauncher.Trace);
        void Ui(Action a) => Dispatcher.UIThread.Post(() => { if (_client == c) a(); });
        c.ConnectedChanged += on => Ui(() => { Connected = on; if (on) foreach (var f in _friends.Friends.Where(f => !f.Accepted)) _ = c.RequestAsync(f.Id); });
        c.FriendOnline += (id, on) => Ui(() => OnFriend(id, on));
        c.Requested += id => Ui(() => OnRequest(id));
        c.Received += (id, m) => Ui(() => OnMessage(id, m));
        IsOn = true;
        c.Start();
    }

    private void Disconnect()
    {
        var c = _client;
        _client = null;
        IsOn = Connected = false;
        foreach (var f in Friends) f.Online = false;
        if (c is not null) _ = c.DisposeAsync().AsTask();
    }

    private void Allow() => _allowed = Hidden ? [] : [.. _friends.Friends.Select(f => f.Id)];

    private void Sync()
    {
        foreach (var gone in Friends.Where(r => _friends.Get(r.Id) is null).ToList()) Friends.Remove(gone);
        foreach (var f in _friends.Friends)
        {
            var row = Friends.FirstOrDefault(r => r.Id == f.Id);
            if (row is null) Friends.Add(row = new PartyFriendRow(f.Id));
            row.Name = f.Name;
            row.Accepted = f.Accepted;
            row.Online = _client?.IsOnline(f.Id) ?? false;
        }
        OnPropertyChanged(nameof(HasFriends));
        OnPropertyChanged(nameof(NobodyOnline));
    }

    private void FriendsChanged() { Allow(); Sync(); _ = _client?.FriendsChangedAsync(); }

    private void OnFriend(string id, bool on)
    {
        if (_friends.Get(id) is not { } f) return;
        if (on && !f.Accepted) _friends.Put(f with { Accepted = true });
        Sync();
        if (Friends.FirstOrDefault(r => r.Id == id) is { } row) row.Online = on;
        OnPropertyChanged(nameof(NobodyOnline));
        if (on) _ = _client?.SendAsync(id, new PartyMessage("hi", MyName));
        else foreach (var i in Invites.Where(i => i.From == id && !i.IsRequest).ToList()) Drop(i);
    }

    private void OnRequest(string id)
    {
        if (_friends.IsBlocked(id) || _friends.Get(id) is not null || Invites.Any(i => i.From == id) || Invites.Count >= 20) return;
        Add(new PartyInvite(id, "Friend request", "From the code " + PartyIdentity.Pretty(id), ""));
    }

    private void OnMessage(string id, PartyMessage m)
    {
        if (_friends.Get(id) is not { } f) return;
        if (m.Name.Length > 0 && m.Name != f.Name) { _friends.Put(f with { Name = m.Name, Accepted = true }); Sync(); }
        string name = m.Name.Length > 0 ? m.Name : Friends.First(r => r.Id == id).Title;
        switch (m.Kind)
        {
            case "invite" when XStream.Core.Together.TogetherInvite.TryParse(m.Code, out _) is not null:
                foreach (var old in Invites.Where(i => i.From == id && !i.IsRequest && !i.Voice).ToList()) Drop(old);
                Add(new PartyInvite(id, $"{name} invited you", m.Game.Length > 0 ? "Playing " + m.Game : "To their stream", m.Code));
                break;
            case "reply" when _stream.IsSharing && _invited.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(15): _stream.AcceptReply(m.Code); break;
            case var k when k.StartsWith("party", StringComparison.Ordinal): OnVoiceMessage(id, name, m); break;
            case "decline" when _invited.ContainsKey(id):
                if (Friends.FirstOrDefault(r => r.Id == id) is { } row) row.Invited = false;
                _say($"{name} can't join right now.");
                break;
        }
    }

    private void Add(PartyInvite i) { Invites.Insert(0, i); OnPropertyChanged(nameof(HasInvites)); }
    private void Drop(PartyInvite i) { Invites.Remove(i); OnPropertyChanged(nameof(HasInvites)); }

    [RelayCommand]
    private void AddFriend()
    {
        if (PartyIdentity.ParseCode(AddCode) is not { } id) { Note = "That isn't a friend code. They're 24 letters and numbers."; return; }
        if (id == _me?.Id) { Note = "That's your own code."; return; }
        Befriend(id);
        AddCode = "";
        Note = "Added. They need to add you too, or accept your request next time you're both online.";
    }

    private void Befriend(string id)
    {
        if (_friends.Get(id) is null) _friends.Put(new PartyFriend(id));
        FriendsChanged();
        _ = _client?.RequestAsync(id);
    }

    [RelayCommand] private void Remove(PartyFriendRow? f) { if (f is null) return; _friends.Remove(f.Id); FriendsChanged(); }
    [RelayCommand] private void Block(PartyFriendRow? f) { if (f is null) return; _friends.Block(f.Id); FriendsChanged(); }

    [RelayCommand]
    private void Accept(PartyInvite? i)
    {
        if (i is null) return;
        if (i.IsRequest) { Drop(i); Befriend(i.From); return; }
        if (i.Voice) { Drop(i); JoinVoice(i); return; }
        if (_stream.IsRunning) { Note = "End your stream first, then join."; return; }
        Drop(i);
        _joinedFrom = i.From;
        _stream.StartGuest(i.Code, MyName);
    }

    [RelayCommand]
    private void Decline(PartyInvite? i)
    {
        if (i is null) return;
        Drop(i);
        if (!i.IsRequest) _ = _client?.SendAsync(i.From, new PartyMessage(i.Voice ? "party-no" : "decline", MyName));
    }

    /// <summary>Invites a friend to your stream (sharing it first if it isn't yet).</summary>
    [RelayCommand]
    private void Invite(PartyFriendRow? f)
    {
        if (f is null) return;
        if (!_stream.CanShare) { Note = "Start a stream first, then invite friends to it."; return; }
        _toInvite.Add(f.Id);
        f.Invited = true;
        if (!_stream.IsSharing) _stream.ShareTogetherCommand.Execute(null);
        SendWaitingInvites();
    }

    private void SendWaitingInvites()
    {
        if (_client is not { } c || _stream.Together is not { Role: "host", Invite: { Length: > 0 } code }) return;
        foreach (var id in _toInvite.ToList())
        {
            _toInvite.Remove(id);
            _invited[id] = DateTime.UtcNow;
            _ = SendInvite(c, id, code);
        }
    }

    private async Task SendInvite(PartyClient c, string id, string code)
    {
        if (await c.SendAsync(id, new PartyMessage("invite", MyName, code, _stream.StartingGame))) return;
        Dispatcher.UIThread.Post(() => { if (Friends.FirstOrDefault(r => r.Id == id) is { } r) { r.Invited = false; Note = $"{r.Title} isn't online."; } });
    }

    [RelayCommand] private async Task CopyCode() { await Platform.CopyAsync(MyCode); Note = "Copied. Send it to your friend."; }

    /// <summary>XSTREAM_DEMO_COUCH (testing): made-up friends, nothing connects.</summary>
    public void Demo()
    {
        IsOn = Connected = true;
        MyCode = "7KQ2WD-M4X9TB-R0VH6C-Z8NE3J";
        Name = "Alex";
        foreach (var (n, on) in new[] { ("Moonbeam42", true), ("QuietOtter", true), ("TeaTime", false) })
            Friends.Add(new PartyFriendRow(n.ToUpperInvariant().PadRight(24, '0')) { Name = n, Online = on, Accepted = true });
        Add(new PartyInvite("y", "QuietOtter invited you", "Voice party · 3 people", "VX1", Voice: true));
        Add(new PartyInvite("x", "PixelPilot invited you", "Playing Skyline Rally", "VX1"));
        OnPropertyChanged(nameof(HasFriends));
        OnPropertyChanged(nameof(NobodyOnline));
    }
}
