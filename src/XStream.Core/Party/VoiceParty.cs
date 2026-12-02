using System.Diagnostics;
using XStream.Core.Audio;
using XStream.Core.Together;

namespace XStream.Core.Party;

/// <summary>
/// A voice party of up to eight: nothing but talking, no stream needed. One member carries it (the voices go straight
/// between their computers, never through the party server); when they leave they hand it to someone else first. Events
/// come on background threads.
/// </summary>
public sealed class VoiceParty : IDisposable
{
    /// <summary>Quieter than this isn't sent (a silent room costs nobody any data).</summary>
    public const float GateLevel = 0.012f;
    private const double GateHoldMs = 600;

    private readonly Lock _lock = new();
    private readonly VoiceLinkOptions _o;
    private readonly Action<string> _log;
    private readonly bool _audio;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly VoiceMixer _mixer = new(VoiceLink.MaxMembers);
    private readonly Queue<byte[]> _before = new();
    private readonly Dictionary<string, (bool Muted, float Gain)> _heard = [];
    private readonly Lock _playing = new();
    private readonly SemaphoreSlim _micGate = new(1, 1);
    private VoiceHost? _host, _nextHost;
    private VoiceGuest? _guest, _nextGuest;
    private int _heir = -1;
    private readonly HashSet<int> _movedSlots = [];
    private VoicePlayer? _player;
    private bool _playerFailed, _ended, _leaving, _muted;
    private Microphone? _mic;
    private string _micDevice = "";
    private int _seq;
    private double _selfLoud = double.NegativeInfinity, _gateUntil = double.NegativeInfinity;

    /// <param name="audio">False (testing): no microphone or speakers.</param>
    public VoiceParty(VoiceLinkOptions options, Action<string> log, bool audio = true) { _o = options; _log = log; _audio = audio; }

    public event Action<IReadOnlyList<VoiceMember>>? MembersChanged;
    /// <summary>A code that lets someone in (it changes when someone's removed or the party moves).</summary>
    public event Action<string>? InviteReady;
    /// <summary>Joining: pass this to whoever invited us.</summary>
    public event Action<string>? ReplyReady;
    public event Action? Joined;
    public event Action<VoiceEnd>? Ended;
    public event Action<string>? MicProblem;

    public IReadOnlyList<VoiceMember> Members { get; private set; } = [];
    public string? Invite { get; private set; }
    public bool IsHost { get { lock (_lock) return _host is not null; } }
    public int MySlot { get { lock (_lock) return _host is not null ? 0 : _guest?.Slot ?? -1; } }
    public double NowMs => _clock.Elapsed.TotalMilliseconds;
    public float Volume { get => _mixer.Volume; set => _mixer.Volume = value; }
    public long VoiceReceived { get; private set; }

    public void Create() { lock (_lock) { _host = Wire(new VoiceHost(_o)); _host.Start(); } }

    /// <summary>False: not an invite.</summary>
    public bool Join(string code)
    {
        if (TogetherInvite.TryParse(code, out _) is not { } inv) return false;
        lock (_lock)
        {
            Invite = code;
            _guest = Wire(new VoiceGuest(inv, _o));
            _guest.ReplyReady += r => ReplyReady?.Invoke(r);
            _guest.Start();
        }
        return true;
    }

    /// <summary>Someone we invited is trying to get in: their reply goes to whoever carries the party.</summary>
    public void AcceptReply(string code)
    {
        lock (_lock) { if (_host is { } h) h.AcceptReply(code); else _guest?.SendText("reply:" + code); }
    }

    public void Remove(int slot) { lock (_lock) _host?.Kick(slot); }

    // ---- The connection, and moving it when the host leaves ----

    private VoiceHost Wire(VoiceHost h)
    {
        h.Log += _log;
        h.Voice += (slot, seq, opus) => { lock (_lock) if (_host != h) return; Hear(slot, seq, opus); };
        h.MembersChanged += () => { lock (_lock) if (_host == h) SetMembers(h.Members); };
        h.InviteReady += code =>
        {
            lock (_lock)
            {
                if (_nextHost == h) { _guest?.SendText("lead-code:" + code); return; }
                if (_host != h) return;
                Invite = code;
            }
            InviteReady?.Invoke(code);
        };
        h.Text += (slot, text) => { lock (_lock) HostText(h, slot, text); };
        h.SetMuted(_muted);
        return h;
    }

    private VoiceGuest Wire(VoiceGuest g)
    {
        g.Log += _log;
        g.Voice += (slot, seq, opus) => { lock (_lock) if (_guest != g) return; Hear(slot, seq, opus); };
        g.MembersChanged += () => { lock (_lock) if (_guest == g) SetMembers(g.Members); };
        g.Text += (_, text) => { lock (_lock) if (_guest == g) GuestText(g, text); };
        g.Joined += _ =>
        {
            lock (_lock)
            {
                // In at the party's new home: nobody switches until everyone's there (the old host says goodbye).
                if (_nextGuest == g) { _guest?.SendText("moved"); return; }
                if (_guest != g) return;
            }
            lock (_lock) if (g.Members.Count > 0) SetMembers(g.Members);
            StartMic();
            Joined?.Invoke();
        };
        g.Ended += why =>
        {
            lock (_lock)
            {
                if (_nextGuest == g) { _nextGuest = null; Later(g); return; }
                if (_guest != g) return;
                // The host has gone, and the party's moving: carry on there.
                if (why is VoiceEnd.HostLeft or VoiceEnd.Lost && (_nextHost is not null || _nextGuest is not null)) { Promote(); return; }
            }
            Finish(why);
        };
        g.SetMuted(_muted);
        return g;
    }

    private void HostText(VoiceHost h, int slot, string text)
    {
        if (h == _host && text.StartsWith("reply:", StringComparison.Ordinal)) h.AcceptReply(text[6..]);
        if (h != _host || !_leaving) return;
        if (slot == _heir && text.StartsWith("lead-code:", StringComparison.Ordinal))
            foreach (var m in h.Members.Where(m => m.Slot != 0 && m.Slot != _heir)) h.SendText(m.Slot, "move:" + text[10..]);
        else if (text.StartsWith("move-reply:", StringComparison.Ordinal)) h.SendText(_heir, text);
        else if (text == "moved") _movedSlots.Add(slot);
    }

    private void GuestText(VoiceGuest g, string text)
    {
        if (text.StartsWith("invite:", StringComparison.Ordinal)) { Invite = text[7..]; InviteReady?.Invoke(Invite); }
        else if (text == "lead" && _nextHost is null)
        {
            _nextHost = Wire(new VoiceHost(_o));
            _nextHost.Start();
        }
        else if (text.StartsWith("move-reply:", StringComparison.Ordinal)) _nextHost?.AcceptReply(text[11..]);
        else if (text.StartsWith("move:", StringComparison.Ordinal) && _nextGuest is null && TogetherInvite.TryParse(text[5..], out _) is { } inv)
        {
            var n = _nextGuest = Wire(new VoiceGuest(inv, _o));
            Invite = text[5..];
            n.ReplyReady += r => { lock (_lock) g.SendText("move-reply:" + r); };
            n.Start();
        }
    }

    /// <summary>The party's new home takes over from the old one. Holding the lock.</summary>
    private void Promote()
    {
        for (int s = 0; s < VoiceLink.MaxMembers; s++) _mixer.Remove(s);
        if (_guest is { } old) Later(old);
        if (_nextHost is { } h)
        {
            (_host, _nextHost, _guest) = (h, null, null);
            SetMembers(h.Members);
            if (h.Invite is { } code) { Invite = code; InviteReady?.Invoke(code); }
        }
        else if (_nextGuest is { } g)
        {
            (_guest, _nextGuest) = (g, null);
            if (g.Members.Count > 0) SetMembers(g.Members);
            if (Invite is { } code) InviteReady?.Invoke(code);
        }
    }

    /// <summary>Closed on another thread (this may be its own).</summary>
    private static void Later(IDisposable d) => _ = Task.Run(d.Dispose);

    private void SetMembers(IReadOnlyList<VoiceMember> m)
    {
        var was = Members;
        Members = m;
        foreach (var gone in was.Where(x => m.All(y => y.Slot != x.Slot || y.Name != x.Name))) _mixer.Remove(gone.Slot);
        lock (_heard)
            foreach (var x in m)
                if (_heard.TryGetValue(x.Name, out var h)) { _mixer.SetMuted(x.Slot, h.Muted); _mixer.SetGain(x.Slot, h.Gain); }
        MembersChanged?.Invoke(m);
    }

    /// <summary>Leaves. The one carrying the party passes it on first (a few seconds at most); the microphone and sound stop at once.</summary>
    public async Task LeaveAsync()
    {
        VoiceHost? h;
        lock (_lock)
        {
            if (_ended) return;
            _ended = _leaving = true;
            h = _host;
        }
        StopAudio();
        if (h is not null && h.Members.Where(m => m.Slot != 0).ToList() is { Count: > 1 } others)
        {
            lock (_lock) _heir = others[0].Slot;
            h.SendText(_heir, "lead");
            var until = DateTime.UtcNow.AddSeconds(8);
            bool Waiting() { lock (_lock) return h.Members.Any(m => m.Slot != 0 && m.Slot != _heir && !_movedSlots.Contains(m.Slot)); }
            while (DateTime.UtcNow < until && Waiting()) await Task.Delay(50).ConfigureAwait(false);
        }
        Close();
    }

    private void Finish(VoiceEnd why)
    {
        lock (_lock) { if (_ended) return; _ended = true; }
        Task.Run(() => { StopAudio(); Close(); });
        Ended?.Invoke(why);
    }

    private void Close()
    {
        List<IDisposable?> all;
        lock (_lock) { all = [_host, _guest, _nextHost, _nextGuest]; _host = _nextHost = null; _guest = _nextGuest = null; }
        foreach (var d in all) d?.Dispose();
        _mixer.Dispose();
    }

    // ---- Sound ----

    private void Hear(int slot, ushort seq, byte[] opus)
    {
        if (_ended) return;
        VoiceReceived++;
        if (_audio && _player is null && !_playerFailed)
            lock (_playing)
                if (_player is null && !_playerFailed && !_ended)
                    try { _player = new VoicePlayer(_mixer, () => NowMs); }
                    catch (Exception e) { _playerFailed = true; _log("Party voice: no speakers (" + e.Message + ")"); }
        _mixer.Push(slot, seq, opus, NowMs);
    }

    /// <summary>Which microphone ("" is the system's), then on unless muted.</summary>
    public void UseMic(string device) { _micDevice = device; if (IsHost) StartMic(); }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            lock (_lock) { _host?.SetMuted(value); _guest?.SetMuted(value); _nextHost?.SetMuted(value); _nextGuest?.SetMuted(value); }
            StartMic();
        }
    }

    /// <summary>The microphone is open only while it's unmuted.</summary>
    private void StartMic()
    {
        if (!_audio) return;
        _ = Task.Run(async () =>
        {
            await _micGate.WaitAsync();
            try
            {
                bool want = !_muted && !_ended && MySlot >= 0;
                if (want && _mic is null)
                {
                    var m = new Microphone();
                    m.Frame += f => OnMic(f, m.Level);
                    try { m.Start(Microphone.Pick(_micDevice, false, Microphone.Devices())); _mic = m; }
                    catch (Exception e) { m.Dispose(); _log("Party voice: " + e.Message); MicProblem?.Invoke("No microphone found. You can still hear everyone."); }
                }
                else if (!want && _mic is not null) { _mic.Dispose(); _mic = null; lock (_before) _before.Clear(); }
            }
            finally { _micGate.Release(); }
        });
    }

    /// <summary>One 20 ms microphone frame. Sent while there's something to hear (with the moment before it, so words aren't clipped). Public for tests.</summary>
    public void OnMic(byte[] opus, float level)
    {
        if (_muted || _ended) return;
        double now = NowMs;
        if (level > 0.05f) _selfLoud = now;
        if (level > GateLevel) _gateUntil = now + GateHoldMs;
        lock (_before)
        {
            _before.Enqueue(opus);
            if (now > _gateUntil) { while (_before.Count > 3) _before.Dequeue(); return; }
            while (_before.TryDequeue(out var f))
            {
                ushort seq = (ushort)++_seq;
                VoiceLink? link;
                lock (_lock) link = (VoiceLink?)_host ?? _guest;
                link?.SendVoice(f, seq);
            }
        }
    }

    public bool SelfTalking => !_muted && NowMs - _selfLoud < VoiceJitterBuffer.TalkingHoldMs;
    public bool IsTalking(int slot) => slot == MySlot ? SelfTalking : _mixer.IsTalking(slot, NowMs);

    /// <summary>How loud someone is to you, 0-200 percent; 0 mutes them. Kept for that name while the party lasts.</summary>
    public void SetVolume(VoiceMember m, int percent)
    {
        float gain = Math.Clamp(percent, 0, 200) / 100f;
        lock (_heard) _heard[m.Name] = (gain == 0, gain);
        _mixer.SetMuted(m.Slot, gain == 0);
        _mixer.SetGain(m.Slot, gain);
    }

    private void StopAudio()
    {
        _micGate.Wait();
        try { _mic?.Dispose(); _mic = null; }
        finally { _micGate.Release(); }
        lock (_playing) { _player?.Dispose(); _player = null; }
    }

    public void Dispose()
    {
        lock (_lock) { if (_ended) return; _ended = true; }
        StopAudio();
        Close();
    }
}
