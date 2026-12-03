using System.Collections.Concurrent;
using System.Text;
using XStream.Core.Party;
using XStream.Core.Security;

/// <summary>Vexel friends: identities and codes, encryption, the encrypted friend list, and (with VEXEL_PARTY_SERVER set) real clients through a real server.</summary>
static class PartyTests
{
    private static void Eq<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}"); }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private sealed class Mem : ISecretStore
    {
        private readonly Dictionary<string, string> _d = [];
        public string Name => "memory";
        public string? Get(string key) => _d.GetValueOrDefault(key);
        public void Set(string key, string value) => _d[key] = value;
        public void Delete(string key) => _d.Remove(key);
    }

    private static PartyPeer Peer(PartyIdentity p) => PartyPeer.Verify(p.Id, p.Key, p.Dh, p.DhSig)!;

    public static IEnumerable<(string, Action)> All =>
    [
        ("Party: an identity keeps its friend code, and codes are read however they're typed", () =>
        {
            using var a = PartyIdentity.New();
            using var again = PartyIdentity.Import(a.Export())!;
            Eq(a.Id, again.Id); Eq(24, a.Id.Length);
            Eq(a.Id, PartyIdentity.ParseCode(" " + PartyIdentity.Pretty(a.Id).ToLowerInvariant() + "\n"));
            Eq("001111" + "234567" + "89ABCD" + "EFGHJK", PartyIdentity.ParseCode("OoIiLl-234567-89abcd-efghjk"));
            Eq<string?>(null, PartyIdentity.ParseCode("short"));
            True(PartyIdentity.Import("nonsense") is null && PartyIdentity.Import("a.b") is null, "bad keys refused");
        }),
        ("Party: messages open only for who they're for, from who they're from, unchanged; swapped keys are refused", () =>
        {
            using var a = PartyIdentity.New(); using var b = PartyIdentity.New(); using var c = PartyIdentity.New();
            var text = Encoding.UTF8.GetBytes("hello");
            var sealed1 = a.Seal(Peer(b), text);
            Eq("hello", Encoding.UTF8.GetString(b.Open(Peer(a), sealed1)!));
            True(c.Open(Peer(a), sealed1) is null, "someone else");
            True(b.Open(Peer(c), sealed1) is null, "pretending to be from another");
            True(a.Open(Peer(a), sealed1) is null, "sent back");
            for (int i = 0; i < sealed1.Length; i += 7) { var bad = (byte[])sealed1.Clone(); bad[i] ^= 1; True(b.Open(Peer(a), bad) is null, "changed at " + i); }
            True(b.Open(Peer(a), []) is null && b.Open(Peer(a), null) is null && b.Open(Peer(a), new byte[200]) is null, "rubbish");
            True(!a.Seal(Peer(b), text).SequenceEqual(sealed1), "different each time");
            True(PartyPeer.Verify(a.Id, c.Key, c.Dh, c.DhSig) is null, "another's keys under a's code");
            True(PartyPeer.Verify(a.Id, a.Key, c.Dh, c.DhSig) is null, "another's encryption key");
            True(PartyPeer.Verify(a.Id, a.Key, a.Dh, new byte[64]) is null, "unsigned");
        }),
        ("Party: the friend list is encrypted on disk, survives a restart, and deletes completely", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-party-" + Guid.NewGuid().ToString("N"), "friends.bin");
            var mem = new Mem();
            try
            {
                var f = new PartyFriends(file, mem);
                f.Put(new("AAAAAAAAAAAAAAAAAAAAAAAA", "Moonbeam42", true));
                f.Put(new("BBBBBBBBBBBBBBBBBBBBBBBB"));
                f.Block("BBBBBBBBBBBBBBBBBBBBBBBB");
                True(!Encoding.Latin1.GetString(File.ReadAllBytes(file)).Contains("Moonbeam"), "not readable");
                var g = new PartyFriends(file, mem);
                Eq("Moonbeam42", g.Friends.Single().Name);
                True(g.IsBlocked("BBBBBBBBBBBBBBBBBBBBBBBB"), "blocked");
                Eq(0, new PartyFriends(file, new Mem()).Friends.Count); // without the key: nothing
                mem.Set(PartyIdentity.SecretKey, "x");
                g.DeleteAll();
                True(!File.Exists(file) && mem.Get(PartyIdentity.SecretKey) is null, "gone");
            }
            finally { if (Directory.Exists(Path.GetDirectoryName(file))) Directory.Delete(Path.GetDirectoryName(file)!, true); }
        }),
        ("Party: only secure servers, and names are made safe to show", () =>
        {
            Eq("wss://party.example.com/party", PartyClient.ParseServer("wss://party.example.com")?.ToString());
            True(PartyClient.ParseServer("ws://party.example.com") is null && PartyClient.ParseServer("https://x") is null && PartyClient.ParseServer("") is null, "insecure or not one");
            True(PartyClient.ParseServer("ws://localhost:8080") is not null, "this computer");
            Eq("Sam", PartyClient.Clean(" Sa\nm‮ ", 24));
            Eq("abc", PartyClient.Clean("abcdef", 3));
        }),
        ("Party: notices for a stream stay on one line", () =>
        {
            Eq("notice Sam\tJoin us now", XStream.Player.StreamLink.NoticeLine("Sam", "Join us\nnow"));
            True(!XStream.Player.StreamLink.Handle("stop") && XStream.Player.StreamLink.Handle("notice A\tB"), "only notices");
        }),
        ("Vexel's menu over a stream: the game gets nothing until it closes and the buttons are let go", () =>
        {
            var emitted = new List<string>();
            var was = XStream.Player.StreamLink.Emit;
            try
            {
                XStream.Player.StreamLink.Emit = e => emitted.Add(e.Type);
                var ov = new XStream.Player.StreamOverlay("Xbox", new XStream.Core.Config.AppSettings(), false);
                XStream.Core.Xbox.GamepadState[] none = [default], a = [new() { Buttons = XStream.Core.Xbox.GamepadButtons.B }];
                ov.OnKey(27);
                True(ov.MenuOpen && emitted.Count == 0, "no launcher menu: its own");
                ov.OnKey(27);
                XStream.Player.StreamLink.Handle("vexel-menu on");
                ov.OnKey(27);
                True(!ov.MenuOpen && ov.HoldsInput && emitted.SequenceEqual(["menu"]), "asks the launcher");
                True(ov.OnPad(a), "held");
                XStream.Player.StreamLink.Handle("hold off");
                True(ov.OnPad(a), "B that closed it isn't the game's");
                True(!ov.OnPad(none) && !ov.OnPad(a) && !ov.HoldsInput, "the game's again");
                XStream.Player.StreamLink.Handle("own-menu");
                True(ov.MenuOpen, "stream options");
            }
            finally { XStream.Player.StreamLink.Handle("vexel-menu off"); XStream.Player.StreamLink.Emit = was; }
        }),
        ("Party: a voice party of four: everyone hears everyone, one's removed for good, and it carries on when the host leaves", () =>
        {
            var o = new VoiceLinkOptions("Host", Stun: false, PortMapping: false, Loopback: true);
            var all = new List<VoiceParty>();
            void Until(Func<bool> c, string what, int s = 12) { var t = DateTime.UtcNow.AddSeconds(s); while (!c() && DateTime.UtcNow < t) Thread.Sleep(20); True(c(), what); }
            VoiceParty New(string name) { var p = new VoiceParty(o with { Name = name }, _ => { }, audio: false); all.Add(p); return p; }
            try
            {
                var host = New("Host");
                host.Create();
                Until(() => host.Invite is not null, "invite");
                True(!New("X").Join("nonsense"), "not an invite");
                string[] names = ["Ann", "Bo", "Cy"];
                var guests = names.Select(n => { var g = New(n); g.ReplyReady += host.AcceptReply; True(g.Join(host.Invite!), "join"); return g; }).ToArray();
                Until(() => host.Members.Count == 4 && guests.All(g => g.Members.Count == 4 && g.MySlot > 0), "all in");
                Eq(4, guests.Append(host).Select(p => p.MySlot).Distinct().Count());
                void Talk(VoiceParty p) { for (int i = 0; i < 5; i++) p.OnMic([0xF8, 0xFF, 0xFE], 0.5f); }
                long[] Heard(VoiceParty[] ps) => ps.Select(p => p.VoiceReceived).ToArray();
                Talk(guests[0]);
                Until(() => Heard([host, guests[1], guests[2]]).All(v => v == 5), "heard by the others");
                Eq(0L, guests[0].VoiceReceived);
                guests[1].OnMic([0xF8, 0xFF, 0xFE], 0.001f); Thread.Sleep(150);
                Eq(5L, host.VoiceReceived); // silence isn't sent
                guests[1].Muted = true;
                Until(() => host.Members.Any(m => m is { Name: "Bo", Muted: true }) && guests[2].Members.Any(m => m is { Name: "Bo", Muted: true }), "mute shows");
                guests[1].Muted = false;
                // Someone removed can't use the old invite again; a member's copy of the new one works.
                var old = host.Invite!;
                VoiceEnd? why = null; guests[2].Ended += e => why = e;
                host.Remove(guests[2].MySlot);
                try { Until(() => why == VoiceEnd.Removed && host.Members.Count == 3 && guests[0].Members.Count == 3 && guests[0].Invite == host.Invite && host.Invite != old, "removed"); }
                catch { throw new Exception($"removed {why} {host.Members.Count} {guests[0].Members.Count} {guests[0].Invite == host.Invite} {host.Invite != old}"); }
                var back = New("Cy"); back.ReplyReady += host.AcceptReply; back.Join(old); Thread.Sleep(900);
                Eq(3, host.Members.Count); back.Dispose();
                var dee = New("Dee"); dee.ReplyReady += guests[0].AcceptReply; dee.Join(guests[0].Invite!);
                Until(() => host.Members.Count == 4 && dee.Members.Count == 4, "invited by a member");
                // The host leaves: the others carry on together.
                VoiceParty[] rest = [guests[0], guests[1], dee];
                var leaving = host.LeaveAsync();
                Until(() => rest.Count(p => p.IsHost) == 1 && rest.All(p => p.Members.Count == 3 && p.MySlot >= 0 && !p.Members.Any(m => m.Name == "Host")), "moved");
                leaving.Wait(TimeSpan.FromSeconds(10));
                var before = Heard(rest);
                Talk(rest[2]);
                Until(() => rest[0].VoiceReceived == before[0] + 5 && rest[1].VoiceReceived == before[1] + 5, "still talking");
                // Full at eight.
                var lead = rest.Single(p => p.IsHost);
                for (int i = 0; i < 5; i++) { var p = New("P" + i); p.ReplyReady += lead.AcceptReply; p.Join(lead.Invite!); }
                Until(() => lead.Members.Count == 8, "eight");
                VoiceEnd? full = null; var ninth = New("Ninth"); ninth.Ended += e => full = e; ninth.Join(lead.Invite!);
                Until(() => full == VoiceEnd.Full, "full");
            }
            finally { foreach (var p in all) p.Dispose(); }
        }),
        ("Party: two friends through a real server (VEXEL_PARTY_SERVER)", () =>
        {
            if (PartyClient.ParseServer(Environment.GetEnvironmentVariable("VEXEL_PARTY_SERVER")) is not { } server) return;
            using var a = PartyIdentity.New(); using var b = PartyIdentity.New();
            var fa = new ConcurrentDictionary<string, bool>(); var fb = new ConcurrentDictionary<string, bool>();
            var ca = new PartyClient(server, a, () => fa.Keys.ToArray()); var cb = new PartyClient(server, b, () => fb.Keys.ToArray());
            string? asked = null; PartyMessage? got = null;
            cb.Requested += id => asked = id;
            cb.Received += (id, m) => { if (id == a.Id) got = m; };
            void Until(Func<bool> c, string what) { var t = DateTime.UtcNow.AddSeconds(8); while (!c() && DateTime.UtcNow < t) Thread.Sleep(20); True(c(), what); }
            try
            {
                ca.Start(); cb.Start();
                Until(() => ca.Connected && cb.Connected, "connected");
                fa[b.Id] = true; ca.FriendsChangedAsync().Wait();
                ca.RequestAsync(b.Id).Wait();
                Until(() => asked == a.Id, "asked");
                True(!ca.IsOnline(b.Id), "not visible until accepted");
                True(!ca.SendAsync(b.Id, new("hi", "A")).Result, "can't message yet");
                fb[a.Id] = true; cb.FriendsChangedAsync().Wait();
                Until(() => ca.IsOnline(b.Id) && cb.IsOnline(a.Id), "both online");
                True(ca.SendAsync(b.Id, new("invite", "Alex", "VX1-TEST", "Halo")).Result, "sent");
                Until(() => got is { Kind: "invite", Code: "VX1-TEST", Game: "Halo", Name: "Alex" }, "invite arrived");
                // A voice party: the invite and the reply through the server, the voice straight between the two.
                using (var host = new VoiceParty(new VoiceLinkOptions("A", PortMapping: false), _ => { }, audio: false))
                using (var guest = new VoiceParty(new VoiceLinkOptions("B", PortMapping: false), _ => { }, audio: false))
                {
                    ca.Received += (_, m) => { if (m.Kind == "party-reply") host.AcceptReply(m.Code); };
                    cb.Received += (_, m) => { if (m.Kind == "party") guest.Join(m.Code); };
                    guest.ReplyReady += r => cb.SendAsync(a.Id, new("party-reply", "B", r)).Wait();
                    host.InviteReady += c => ca.SendAsync(b.Id, new("party", "A", c, "1")).Wait();
                    host.Create();
                    Until(() => host.Members.Count == 2 && guest.Members.Count == 2, "in the party");
                    guest.OnMic([0xF8, 0xFF, 0xFE], 0.5f);
                    Until(() => host.VoiceReceived == 1, "heard");
                }
                fb.TryRemove(a.Id, out _); cb.FriendsChangedAsync().Wait();
                Until(() => !ca.IsOnline(b.Id), "unfriended");
            }
            finally { ca.DisposeAsync().AsTask().Wait(); cb.DisposeAsync().AsTask().Wait(); }
        }),
    ];
}
