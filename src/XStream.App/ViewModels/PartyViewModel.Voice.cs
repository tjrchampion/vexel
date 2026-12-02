using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Party;

namespace XStream.App.ViewModels;

/// <summary>Someone in the voice party.</summary>
public sealed partial class VoiceRow(VoiceMember member, bool isMe, bool canRemove) : ObservableObject
{
    private static readonly int[] Steps = [100, 150, 200, 0, 50];
    public VoiceMember Member { get; } = member;
    public bool IsMe { get; } = isMe;
    public bool IsOther => !IsMe;
    public bool CanRemove { get; } = canRemove && !isMe;
    public string Name => Member.Name;
    public string Initial => Name[..1].ToUpperInvariant();
    [ObservableProperty] public partial bool Talking { get; set; }
    /// <summary>How loud they are to you (percent); 0 is muted.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status), nameof(VolumeText))] public partial int Volume { get; set; } = 100;
    public string VolumeText => Volume == 0 ? "Muted" : $"{Volume}%";
    public string Status => string.Join("  ·  ", new[] { IsMe ? "You" : "", Member.Muted ? "Microphone off" : "", Volume == 0 ? "Muted by you" : "" }.Where(s => s.Length > 0));
    public bool MicOff => Member.Muted;
    public int NextVolume => Steps[(Array.IndexOf(Steps, Volume) + 1) % Steps.Length];
}

/// <summary>Voice parties: up to eight friends talking, with or without a game. See <see cref="VoiceParty"/>.</summary>
public sealed partial class PartyViewModel
{
    private static readonly TimeSpan InviteLasts = TimeSpan.FromMinutes(15);
    private VoiceParty? _voice;
    private string? _voiceFrom;
    private readonly HashSet<string> _voiceToInvite = [];
    private readonly Dictionary<string, DateTime> _voiceInvited = [];
    private readonly Dictionary<string, int> _volumes = [];
    private DispatcherTimer? _talk;

    public ObservableCollection<VoiceRow> Members { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NotInParty), nameof(PartyCount), nameof(PartyState))] public partial bool InParty { get; set; }
    public bool NotInParty => !InParty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PartyState))] public partial bool VoiceConnecting { get; set; }
    /// <summary>Your microphone's off (and closed: nothing listens).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MuteText), nameof(MuteShort), nameof(VoiceIcon), nameof(VoiceLive))] public partial bool VoiceMuted { get; set; }
    public bool VoiceLive => !VoiceMuted;
    /// <summary>You're being heard right now (the light in the top bar).</summary>
    [ObservableProperty] public partial bool Speaking { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasVoiceNote))] public partial string VoiceNote { get; set; } = "";
    public bool HasVoiceNote => VoiceNote.Length > 0;
    public string MuteShort => VoiceMuted ? "Unmute" : "Mute";
    public string MuteText => VoiceMuted ? "Turn microphone on" : "Mute microphone";
    public string VoiceIcon => VoiceMuted ? "Icon.MicOff" : "Icon.Mic";
    public int PartyCount => Members.Count;
    public string PartyState => !InParty ? "" : VoiceConnecting ? "Connecting…" : Members.Count == 1 ? "Just you so far" : $"{Members.Count} people";
    public bool PartyFull => Members.Count >= VoiceLink.MaxMembers;
    public bool CanInviteMore => InParty && !PartyFull;
    public bool NobodyOnline => !Friends.Any(f => f.Online);
    /// <summary>The party panel should show (joined from a notification).</summary>
    public event Action? ShowParty;

    partial void OnVoiceMutedChanged(bool value) { if (_voice is { } v) v.Muted = value; }

    private VoiceParty NewVoice()
    {
        var p = _voice = new VoiceParty(new VoiceLinkOptions(MyName), StreamLauncher.Trace) { Volume = _settings.Current.VoiceVolume / 100f };
        // Push to talk: quiet until you hold the key (F9, or the microphone button in a stream) or turn it on here.
        VoiceMuted = _settings.Current.PushToTalk;
        p.Muted = VoiceMuted;
        void Ui(Action a) => Dispatcher.UIThread.Post(() => { if (_voice == p) a(); });
        p.MembersChanged += _ => Ui(SyncMembers);
        p.InviteReady += _ => Ui(() => { VoiceConnecting = false; SendVoiceInvites(); });
        p.ReplyReady += r => Ui(() => { if (_voiceFrom is { } f) _ = _client?.SendAsync(f, new PartyMessage("party-reply", MyName, r)); });
        p.Joined += () => Ui(() => { VoiceConnecting = false; SyncMembers(); XStream.Core.Audio.UiSounds.Play(XStream.Core.Audio.UiSound.Open); });
        p.Ended += why => Ui(() =>
        {
            Ended();
            VoiceNote = why switch
            {
                VoiceEnd.HostLeft => "The party ended.",
                VoiceEnd.Removed => "You were removed from the party.",
                VoiceEnd.Full => "That party is full (eight people).",
                VoiceEnd.WrongVersion => "Your friend has a different version of Vexel. Update both and try again.",
                VoiceEnd.Unreachable => "Couldn't connect. Your router and your friend's may not allow a direct connection.",
                _ => "The connection to the party was lost.",
            };
            _say(VoiceNote);
        });
        p.MicProblem += t => Ui(() => VoiceNote = t);
        VoiceNote = "";
        InParty = VoiceConnecting = true;
        _talk ??= new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => Talk());
        _talk.Start();
        return p;
    }

    [RelayCommand]
    private void StartParty()
    {
        if (InParty || !IsOn) return;
        _voiceFrom = null;
        var p = NewVoice();
        p.Create();
        SyncMembers();
        p.UseMic(_settings.Current.MicDevice);
    }

    private void JoinVoice(PartyInvite i)
    {
        LeaveParty();
        _voiceFrom = i.From;
        var p = NewVoice();
        p.UseMic(_settings.Current.MicDevice);
        if (!p.Join(i.Code)) { Ended(); VoiceNote = "That invite can't be used."; return; }
        ShowParty?.Invoke();
    }

    [RelayCommand]
    private void LeaveParty()
    {
        if (_voice is not { } v) return;
        Ended();
        VoiceNote = "";
        _ = Task.Run(v.LeaveAsync);
    }

    /// <summary>Vexel is closing: passes the party on first, if it's ours to pass on.</summary>
    public void LeaveNow()
    {
        if (_voice is not { } v) return;
        Ended();
        Task.Run(v.LeaveAsync).Wait(TimeSpan.FromSeconds(8));
    }

    private void Ended()
    {
        _talk?.Stop();
        foreach (var (id, at) in _voiceInvited) if (DateTime.UtcNow - at < InviteLasts) _ = _client?.SendAsync(id, new PartyMessage("party-end", MyName));
        _voice = null;
        _voiceFrom = null;
        _voiceInvited.Clear();
        _voiceToInvite.Clear();
        _volumes.Clear();
        Members.Clear();
        foreach (var f in Friends) f.PartyInvited = false;
        VoiceConnecting = Speaking = InParty = false;
        PartyChanged();
    }

    private void PartyChanged()
    {
        foreach (var n in new[] { nameof(PartyCount), nameof(PartyState), nameof(PartyFull), nameof(CanInviteMore) }) OnPropertyChanged(n);
    }

    private void SyncMembers()
    {
        if (_voice is not { } v) return;
        var want = v.Members;
        int me = v.MySlot;
        if (want.Count > 1 && want.Any(m => m.Slot == me)) VoiceConnecting = false;
        for (int i = Members.Count - 1; i >= 0; i--) if (!want.Contains(Members[i].Member)) Members.RemoveAt(i);
        for (int i = 0; i < want.Count; i++)
        {
            if (i < Members.Count && Members[i].Member == want[i] && Members[i].IsMe == (want[i].Slot == me)) continue;
            while (Members.Count > i) Members.RemoveAt(i);
            Members.Add(new VoiceRow(want[i], want[i].Slot == me, v.IsHost) { Volume = _volumes.GetValueOrDefault(want[i].Name, 100) });
        }
        PartyChanged();
    }

    private void Talk()
    {
        if (_voice is not { } v) return;
        foreach (var m in Members) m.Talking = v.IsTalking(m.Member.Slot);
        Speaking = v.SelfTalking && Members.Count > 1;
    }

    [RelayCommand] private void ToggleMute() => VoiceMuted = !VoiceMuted;

    /// <summary>The microphone key or button: F9 here, or either in a stream ("down", "up", "muted", "unmuted").</summary>
    public void MicKey(string what)
    {
        if (!InParty) return;
        bool hold = _settings.Current.PushToTalk;
        switch (what)
        {
            case "muted": VoiceMuted = true; return;
            case "unmuted": VoiceMuted = false; return;
            case "down": VoiceMuted = !hold && !VoiceMuted; break;
            case "up" when hold: VoiceMuted = true; return;
            default: return;
        }
        if (!hold) Notices?.Invoke("Party", VoiceMuted ? "Microphone muted" : "Microphone on");
    }
    /// <summary>A word for whoever's in a stream (the shell shows it over the game).</summary>
    public event Action<string, string>? Notices;

    /// <summary>Press someone's volume: the next step (100, 150, 200, muted, 50).</summary>
    [RelayCommand]
    private void StepVolume(VoiceRow? r)
    {
        if (r is null || r.IsMe) return;
        r.Volume = _volumes[r.Name] = r.NextVolume;
        _voice?.SetVolume(r.Member, r.Volume);
    }

    [RelayCommand] private void RemoveMember(VoiceRow? r) { if (r is { CanRemove: true }) _voice?.Remove(r.Member.Slot); }

    /// <summary>Invites a friend to the voice party, starting one if need be.</summary>
    [RelayCommand]
    private void InviteToParty(PartyFriendRow? f)
    {
        if (f is null || !f.Online) return;
        if (!InParty) StartParty();
        if (PartyFull) { VoiceNote = "The party is full (eight people)."; return; }
        f.PartyInvited = true;
        _voiceToInvite.Add(f.Id);
        SendVoiceInvites();
        DispatcherTimer.RunOnce(() => f.PartyInvited = false, TimeSpan.FromSeconds(30));
    }

    private void SendVoiceInvites()
    {
        if (_client is not { } c || _voice is not { Invite: { Length: > 0 } code } v) return;
        foreach (var id in _voiceToInvite.ToList())
        {
            _voiceToInvite.Remove(id);
            _voiceInvited[id] = DateTime.UtcNow;
            _ = Send(id);
        }
        async Task Send(string id)
        {
            if (await c.SendAsync(id, new PartyMessage("party", MyName, code, Math.Max(1, v.Members.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)))) return;
            Dispatcher.UIThread.Post(() => { if (Friends.FirstOrDefault(r => r.Id == id) is { } r) { r.PartyInvited = false; VoiceNote = $"{r.Title} isn't online."; } });
        }
    }

    private void OnVoiceMessage(string id, string name, PartyMessage m)
    {
        var theirs = Invites.Where(i => i.From == id && i.Voice).ToList();
        switch (m.Kind)
        {
            case "party" when XStream.Core.Together.TogetherInvite.TryParse(m.Code, out _) is not null:
                foreach (var old in theirs) Drop(old);
                int n = int.TryParse(m.Game, out int x) ? Math.Clamp(x, 1, VoiceLink.MaxMembers) : 1;
                Add(new PartyInvite(id, $"{name} invited you", n == 1 ? "To a voice party" : $"To a voice party · {n} people", m.Code, Voice: true));
                break;
            case "party-end": foreach (var old in theirs) Drop(old); break;
            case "party-reply" when _voiceInvited.TryGetValue(id, out var at) && DateTime.UtcNow - at < InviteLasts: _voice?.AcceptReply(m.Code); break;
            case "party-no" when _voiceInvited.Remove(id):
                if (Friends.FirstOrDefault(r => r.Id == id) is { } row) row.PartyInvited = false;
                VoiceNote = $"{name} can't join right now.";
                break;
        }
    }

    /// <summary>XSTREAM_DEMO_COUCH=voice (testing): a made-up party; nothing connects or listens.</summary>
    public void DemoVoice()
    {
        foreach (var (i, n, muted, talking) in new[] { (0, "Alex", false, false), (1, "Moonbeam42", false, true), (2, "TeaTime", true, false) })
            Members.Add(new VoiceRow(new VoiceMember(i, n, muted), i == 0, true) { Talking = talking });
        InParty = true;
        PartyChanged();
    }
}
