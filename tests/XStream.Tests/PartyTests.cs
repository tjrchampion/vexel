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
                fb.TryRemove(a.Id, out _); cb.FriendsChangedAsync().Wait();
                Until(() => !ca.IsOnline(b.Id), "unfriended");
            }
            finally { ca.DisposeAsync().AsTask().Wait(); cb.DisposeAsync().AsTask().Wait(); }
        }),
    ];
}
