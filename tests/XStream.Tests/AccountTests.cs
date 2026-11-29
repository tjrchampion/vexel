using System.Net;
using System.Text;
using System.Text.Json;
using XStream.Core.Accounts;
using XStream.Core.Config;
using XStream.Core.Live;
using XStream.Core.Pc;
using XStream.Core.Security;
using XStream.Core.Xbox;

/// <summary>
/// Accounts: the device sign-in flow against a fake server, the QR encoder (decoded back, and a vector checked with
/// macOS's own QR reader), the secret stores, moving the old files in, and expiry (reconnect, not sign out).
/// </summary>
static class AccountTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what} expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static string TempRoot()
    {
        var d = Path.Combine(Path.GetTempPath(), "xstream-acct-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    /// <summary>A fake HTTP server: each request goes to the function with its URL and form body.</summary>
    private sealed class Fake(Func<string, string, (int Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            Seen.Add(req.RequestUri!.ToString() + " " + body);
            var (status, text) = answer(req.RequestUri!.ToString(), body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(text, Encoding.UTF8, "application/json"), RequestMessage = req };
        }
    }

    private static readonly DeviceFlowEndpoints Ep = new("https://login.example/device", "https://login.example/token", "client", "scope");
    private static Func<TimeSpan, CancellationToken, Task> Instant(List<TimeSpan> waits) => (t, _) => { waits.Add(t); return Task.CompletedTask; };
    private const string Code = """{"device_code":"dc","user_code":"ABCD-EFGH","verification_uri":"https://login.example/link","interval":2,"expires_in":600}""";

    /// <summary>A store that always fails, as a locked keychain does.</summary>
    private sealed class Broken : ISecretStore
    {
        public string Name => "broken";
        public string? Get(string key) => throw new IOException("locked");
        public void Set(string key, string value) => throw new IOException("locked");
        public void Delete(string key) => throw new IOException("locked");
    }

    /// <summary>A store that saves something else than it was given (the migration must notice and keep the file).</summary>
    private sealed class Lossy : ISecretStore
    {
        public string Name => "lossy";
        public string? Get(string key) => "garbled";
        public void Set(string key, string value) { }
        public void Delete(string key) { }
    }

    public static IEnumerable<(string, Action)> All =>
    [
        // ---- Device flow -------------------------------------------------------------------------------------------
        ("Device flow: polls through pending and slow_down, then returns the tokens", () =>
        {
            int polls = 0;
            var fake = new Fake((url, body) => url.EndsWith("/device") ? (200, Code) : ++polls switch
            {
                1 => (400, """{"error":"authorization_pending"}"""),
                2 => (400, """{"error":"slow_down"}"""),
                3 => (400, """{"error":"authorization_pending"}"""),
                _ => (200, """{"access_token":"at","refresh_token":"rt","expires_in":3600}"""),
            });
            var waits = new List<TimeSpan>();
            var flow = new DeviceFlow(new HttpClient(fake), Ep, Instant(waits));
            var auth = flow.StartAsync().GetAwaiter().GetResult();
            Eq("ABCD-EFGH", auth.UserCode); Eq("https://login.example/link", auth.QrText);
            var tokens = flow.PollAsync(auth).GetAwaiter().GetResult();
            Eq("at", tokens["access_token"]!.GetValue<string>());
            Eq(4, polls, "polls");
            // RFC 8628: slow_down adds 5 seconds to the interval from then on.
            Eq("2,2,7,7", string.Join(",", waits.Select(w => w.TotalSeconds)), "waits");
            True(fake.Seen[1].Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code") && fake.Seen[1].Contains("device_code=dc"), "token request");
        }),
        ("Device flow: declined, expired and Twitch-style errors", () =>
        {
            AccountException? declined = null;
            var flow = new DeviceFlow(new HttpClient(new Fake((u, _) => u.EndsWith("/device") ? (200, Code) : (400, """{"error":"access_denied"}"""))), Ep, Instant([]));
            try { flow.PollAsync(flow.StartAsync().GetAwaiter().GetResult()).GetAwaiter().GetResult(); } catch (AccountException ex) { declined = ex; }
            Eq("access_denied", declined?.Code);
            bool timedOut = false;
            flow = new DeviceFlow(new HttpClient(new Fake((u, _) => u.EndsWith("/device") ? (200, Code) : (400, """{"error":"expired_token"}"""))), Ep, Instant([]));
            try { flow.PollAsync(flow.StartAsync().GetAwaiter().GetResult()).GetAwaiter().GetResult(); } catch (TimeoutException) { timedOut = true; }
            True(timedOut, "expired_token is a timeout");
            // Twitch: the error is in "message", and its page link already carries the code.
            int n = 0;
            var twitch = new DeviceFlowEndpoints("https://id.twitch.tv/oauth2/device", "https://id.twitch.tv/oauth2/token", "c", "channel:read:stream_key");
            var fake = new Fake((u, _) => u.EndsWith("/device")
                ? (200, """{"device_code":"d","user_code":"WXYZ","verification_uri":"https://www.twitch.tv/activate?device-code=WXYZ","interval":5,"expires_in":1800}""")
                : ++n == 1 ? (400, """{"status":400,"message":"authorization_pending"}""") : (200, """{"access_token":"a","refresh_token":"r","expires_in":100}"""));
            flow = new DeviceFlow(new HttpClient(fake), twitch, Instant([]));
            var a = flow.StartAsync().GetAwaiter().GetResult();
            Eq("https://www.twitch.tv/activate?device-code=WXYZ", a.VerificationUriComplete);
            flow.PollAsync(a).GetAwaiter().GetResult();
            True(fake.Seen[0].Contains("scopes=channel%3Aread%3Astream_key"), "Twitch gets its scopes field");
            // Google: "verification_url", and the client secret goes with the token request.
            var google = new DeviceFlowEndpoints("https://oauth2.googleapis.com/device/code", "https://oauth2.googleapis.com/token", "g", "s", "secret");
            fake = new Fake((u, _) => u.EndsWith("/code")
                ? (200, """{"device_code":"d","user_code":"GGG-HHH","verification_url":"https://www.google.com/device","interval":5,"expires_in":1800}""")
                : (200, """{"access_token":"a","expires_in":100}"""));
            flow = new DeviceFlow(new HttpClient(fake), google, Instant([]));
            a = flow.StartAsync().GetAwaiter().GetResult();
            Eq("https://www.google.com/device", a.QrText);
            flow.PollAsync(a).GetAwaiter().GetResult();
            True(fake.Seen[1].Contains("client_secret=secret"), "Google gets the client secret");
        }),
        ("Twitch account: connect fetches the name and stream key; a refused refresh means Expired", () =>
        {
            var store = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            bool refuse = false;
            var fake = new Fake((u, body) => u switch
            {
                _ when u.EndsWith("/oauth2/device") => (200, """{"device_code":"d","user_code":"WXYZ","verification_uri":"https://www.twitch.tv/activate?device-code=WXYZ","interval":5,"expires_in":1800}"""),
                _ when u.EndsWith("/oauth2/token") && body.Contains("refresh_token") => refuse ? (400, """{"status":400,"message":"Invalid refresh token"}""") : (200, """{"access_token":"at2","refresh_token":"rt2","expires_in":3600}"""),
                _ when u.EndsWith("/oauth2/token") => (200, """{"access_token":"at","refresh_token":"rt","expires_in":1}"""),
                _ when u.Contains("/helix/users") => (200, """{"data":[{"id":"42","login":"tom","display_name":"Tom"}]}"""),
                _ when u.Contains("/helix/streams/key?broadcaster_id=42") => (200, """{"data":[{"stream_key":"live_42_abc"}]}"""),
                _ => (404, "{}"),
            });
            OAuthClient? client = null;
            var twitch = new TwitchAccount(new HttpClient(fake), store, () => client) { Delay = Instant([]) };
            Eq(AccountState.NotSetUp, twitch.State, "no client id");
            client = new OAuthClient("cid");
            Eq(AccountState.NotConnected, twitch.State);
            DeviceAuthorization? shown = null;
            int changes = 0;
            twitch.Changed += () => changes++;
            twitch.ConnectAsync(a => shown = a).GetAwaiter().GetResult();
            Eq("WXYZ", shown?.UserCode);
            Eq(AccountState.Connected, twitch.State); Eq("Tom", twitch.UserName);
            Eq("Connected as Tom", AccountText.Status(twitch));
            Eq("live_42_abc", StreamKeyStore.Fetched(LiveService.Twitch, store), "key fetched");
            Eq("live_42_abc", StreamKeyStore.LoadFor(LiveService.Twitch, store), "used for Twitch");
            True(changes >= 2, "Changed raised");
            // The access token ran out: renewed quietly (and Twitch's new refresh token kept).
            Eq("at2", twitch.AccessTokenAsync().GetAwaiter().GetResult());
            Eq("rt2", twitch.Saved!.RefreshToken);
            // Next time the refresh is refused: Expired, the name kept for "Reconnect", the key forgotten.
            store.Set(SecretStore.Account("twitch"), JsonSerializer.Serialize(twitch.Saved! with { AccessExpires = DateTimeOffset.UtcNow }));
            refuse = true;
            twitch.RefreshAsync().GetAwaiter().GetResult();
            Eq(AccountState.Expired, twitch.State); Eq("Tom", twitch.UserName);
            Eq("Twitch sign-in expired", AccountText.Status(twitch));
            Eq("", StreamKeyStore.Fetched(LiveService.Twitch, store), "key forgotten");
            twitch.Disconnect();
            Eq(AccountState.NotConnected, twitch.State);
            Eq(null, store.Get(SecretStore.Account("twitch")));
        }),
        ("Twitch account: offline during a refresh is still connected", () =>
        {
            var store = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            store.Set(SecretStore.Account("twitch"), JsonSerializer.Serialize(new SavedAccount("at", "rt", DateTimeOffset.UtcNow, "42", "Tom")));
            var fake = new Fake((_, _) => throw new HttpRequestException("no network"));
            var twitch = new TwitchAccount(new HttpClient(fake), store, () => new OAuthClient("cid"));
            twitch.RefreshAsync().GetAwaiter().GetResult();
            Eq(AccountState.Connected, twitch.State);
        }),
        ("YouTube account: the key of the stream bound to the persistent broadcast", () =>
        {
            var store = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            var fake = new Fake((u, _) => u switch
            {
                _ when u.EndsWith("/device/code") => (200, """{"device_code":"d","user_code":"GGG-HHH","verification_url":"https://www.google.com/device","interval":5,"expires_in":1800}"""),
                _ when u.EndsWith("/token") => (200, """{"access_token":"at","refresh_token":"rt","expires_in":3600}"""),
                _ when u.Contains("/channels?") => (200, """{"items":[{"id":"UC1","snippet":{"title":"Tom Plays"}}]}"""),
                _ when u.Contains("/liveBroadcasts?") => (200, """{"items":[{"contentDetails":{"boundStreamId":"s2"}}]}"""),
                _ when u.Contains("/liveStreams?") => (200, """{"items":[{"id":"s1","cdn":{"ingestionInfo":{"streamName":"key-one"}}},{"id":"s2","cdn":{"ingestionInfo":{"streamName":"key-two"}}}]}"""),
                _ => (404, "{}"),
            });
            var yt = new YouTubeAccount(new HttpClient(fake), store, () => new OAuthClient("g", "secret")) { Delay = Instant([]) };
            yt.ConnectAsync(_ => { }).GetAwaiter().GetResult();
            Eq("Tom Plays", yt.UserName);
            Eq("key-two", StreamKeyStore.Fetched(LiveService.YouTube, store));
            StreamKeyStore.Save("pasted", store: store);
            Eq("key-two", StreamKeyStore.LoadFor(LiveService.YouTube, store), "the account's key wins for its site");
            Eq("pasted", StreamKeyStore.LoadFor(LiveService.Twitch, store), "the pasted key for a site with no account");
            Eq("pasted", StreamKeyStore.LoadFor(LiveService.Custom, store));
        }),

        // ---- QR codes ----------------------------------------------------------------------------------------------
        ("QR: GF(256) and format bits match the standard", () =>
        {
            Eq((byte)0x1D, QrCode.GfMul(0x80, 0x02), "x^8 reduces by 0x11D");
            Eq((byte)1, QrCode.GfMul(0x8E, 0x02), "2 * 2^-1");
            Eq(0x5412, QrCode.FormatBits(QrEcc.M, 0)); // the standard's examples: M/0 and L/0 (Annex C)
            Eq(0x77C4, QrCode.FormatBits(QrEcc.L, 0));
            Eq(26, QrCode.RawDataModules(1) / 8); Eq(16, QrCode.DataCodewords(1, QrEcc.M)); Eq(2956, QrCode.DataCodewords(40, QrEcc.L));
            Eq("6,22,38", string.Join(",", QrCode.AlignmentPositions(7)));
            Eq("6,30,58,86,114,142,170", string.Join(",", QrCode.AlignmentPositions(40)));
        }),
        ("QR: a known code (checked with macOS's QR reader)", () =>
        {
            // "HELLO" at H: version 1, mask 4. Read back by CoreImage's CIDetector when it was made.
            string want = string.Join("\n",
                "111111100100101111111", "100000101110001000001", "101110100101101011101", "101110100111001011101", "101110100110101011101",
                "100000101110001000001", "111111101010101111111", "000000001110100000000", "000011110100101100010", "101110011100011101111",
                "110011110110100110010", "011101001011101010000", "111100111111000000110", "000000001110000001011", "111111101000111001010",
                "100000101111011100010", "101110101001000110101", "101110100101001001011", "101110100101010111000", "100000100001011000000",
                "111111100101100110101");
            var q = QrCode.Encode("HELLO", QrEcc.H);
            Eq(1, q.Version); Eq(4, q.Mask);
            Eq(want, Text(q));
        }),
        ("QR: sign-in links decode back (format, Reed-Solomon, data) at every size used", () =>
        {
            foreach (var (text, ecc) in new[]
            {
                ("https://www.microsoft.com/link?otc=ABCD1234", QrEcc.M), ("https://www.twitch.tv/activate?device-code=WXYZQRST", QrEcc.M),
                ("https://www.google.com/device", QrEcc.L), (new string('a', 120) + "é✓", QrEcc.Q),
                (string.Concat(Enumerable.Range(0, 300).Select(i => (char)('A' + i % 26))), QrEcc.M),
                (string.Concat(Enumerable.Range(0, 1200).Select(i => (char)('a' + i % 26))), QrEcc.L),
            })
            {
                var q = QrCode.Encode(text, ecc);
                True(q.Ecc >= ecc, "at least the level asked for");
                Eq(text, QrDecoder.Decode(q), $"v{q.Version}");
            }
            True(QrCode.Encode("https://www.microsoft.com/link?otc=ABCD1234").Version <= 4, "a sign-in link stays small (easy to read off a TV)");
        }),

        // ---- Secret stores -----------------------------------------------------------------------------------------
        ("Secret store: the private-file store round-trips and stays private", () =>
        {
            var dir = Path.Combine(TempRoot(), "secrets");
            var s = new FileSecretStore(dir);
            Eq(null, s.Get("xbox-tokens"));
            s.Set("xbox-tokens", "{\"a\":1}"); s.Set("xbox-tokens", "second ✓");
            Eq("second ✓", s.Get("xbox-tokens"));
            s.Set("../escape", "x");
            True(!File.Exists(Path.Combine(dir, "..", "escape")) && Directory.GetFiles(dir).Length == 2, "a key can't leave the folder");
            if (!OperatingSystem.IsWindows())
            {
                Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(dir, "xbox-tokens")), "file 0600");
                Eq(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir), "folder 0700");
            }
            s.Delete("xbox-tokens"); s.Delete("never-there");
            Eq(null, s.Get("xbox-tokens"));
        }),
        ("Secret store: the macOS Keychain round-trips (a throwaway item, deleted after)", () =>
        {
            if (!OperatingSystem.IsMacOS()) return;
            var k = new KeychainSecretStore("Vexel test " + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Eq(null, k.Get("probe"));
                string big = string.Concat(Enumerable.Range(0, 900).Select(i => (char)('a' + i % 26))) + " ✓"; // longer than secret-tool's or security's line limits
                k.Set("probe", big);
                Eq(big, k.Get("probe"));
                k.Set("probe", "changed");
                Eq("changed", k.Get("probe"));
            }
            finally { k.Delete("probe"); }
            Eq(null, k.Get("probe"));
        }),
        ("Secret store: an item another program saved reads as missing without a Keychain prompt; saving it goes to the private file", () =>
        {
            if (!OperatingSystem.IsMacOS()) return;
            string service = "Vexel test " + Guid.NewGuid().ToString("N")[..8];
            // Saved by macOS's own `security` tool, so only that tool may read it without asking (like a sign-in saved by
            // a Vexel build with another signature).
            var add = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/security",
                ["add-generic-password", "-s", service, "-a", "probe", "-w", "from another app"]) { RedirectStandardError = true })!;
            add.WaitForExit();
            Eq(0, add.ExitCode, "security add-generic-password");
            var k = new KeychainSecretStore(service);
            var layered = new LayeredSecretStore(k, new FileSecretStore(Path.Combine(TempRoot(), "secrets")));
            try
            {
                var read = Task.Run(() => k.Get("probe"));
                True(read.Wait(TimeSpan.FromSeconds(10)), "no prompt waiting for an answer");
                Eq(null, read.Result, "another program's item counts as missing");
                var save = Task.Run(() => layered.Set("probe", "ours"));
                True(save.Wait(TimeSpan.FromSeconds(10)), "saving doesn't wait on a prompt either");
                Eq("ours", layered.Get("probe"), "saved (to the private file, as macOS keeps the other item)");
                layered.Delete("probe");
                Eq(null, layered.Get("probe"), "and deleted again without an error");
            }
            finally
            {
                System.Diagnostics.Process.Start("/usr/bin/security", ["delete-generic-password", "-s", service, "-a", "probe"])!.WaitForExit();
            }
        }),
        ("Secret store: Linux uses the keyring only when it's unlocked (a locked one would prompt)", () =>
        {
            True(SecretToolStore.IsUnlocked("b false\n"), "unlocked");
            True(!SecretToolStore.IsUnlocked("b true\n"), "locked: use the private file");
            True(!SecretToolStore.IsUnlocked(""), "no answer (no keyring running): use the private file");
            True(!SecretToolStore.IsUnlocked("Failed to get property Locked: The name is not activatable"), "not running");
        }),
        ("Secret store: on a Steam Deck the private file comes first, so a sign-in survives Desktop Mode to Game Mode", () =>
        {
            True(SecretStore.IsSteamOS("NAME=\"SteamOS\"\nID=steamos\nID_LIKE=arch\n"), "SteamOS");
            True(SecretStore.IsSteamOS("ID=\"steamos\"\n"), "quoted");
            True(!SecretStore.IsSteamOS("NAME=\"Ubuntu\"\nID=ubuntu\nID_LIKE=debian\n"), "Ubuntu");
            True(!SecretStore.IsSteamOS("ID=arch\nID_LIKE=steamos\n"), "only like it");
            // File first, wallet behind it: an old wallet copy is found, and the next save moves it to the file.
            var file = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            var wallet = new FileSecretStore(Path.Combine(TempRoot(), "wallet"));
            wallet.Set("xbox-tokens", "saved by 0.7.1");
            var deck = new LayeredSecretStore(file, wallet);
            Eq("saved by 0.7.1", deck.Get("xbox-tokens"), "found in the wallet");
            deck.Set("xbox-tokens", "refreshed");
            Eq("refreshed", file.Get("xbox-tokens"), "now in the file");
            Eq(null, wallet.Get("xbox-tokens"), "and gone from the wallet");
        }),
        ("Secret store: a locked system store falls back to the private file", () =>
        {
            var file = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            var layered = new LayeredSecretStore(new Broken(), file);
            layered.Set("live-key", "k");
            Eq("k", file.Get("live-key")); Eq("k", layered.Get("live-key"));
            layered.Delete("live-key");
            Eq(null, layered.Get("live-key"));
        }),
        ("Secret store: a test data folder gets its own Keychain name", () =>
        {
            string usual = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".xstream");
            Eq("Vexel", SecretStore.ServiceName(usual));
            True(SecretStore.ServiceName(TempRoot()).StartsWith("Vexel ") && SecretStore.ServiceName("/tmp/a") != SecretStore.ServiceName("/tmp/b"), "tagged");
        }),

        // ---- Moving the old files in -------------------------------------------------------------------------------
        ("Migration: tokens.json, live-key and the PC key move in; the files go only once saved", () =>
        {
            var root = TempRoot();
            Directory.CreateDirectory(Path.Combine(root, "pc"));
            File.WriteAllText(Path.Combine(root, "tokens.json"), "{\"MsaAccessToken\":\"a\"}");
            File.WriteAllText(Path.Combine(root, "live-key"), "live_1");
            File.WriteAllText(Path.Combine(root, "pc", "client.key"), "-----BEGIN PRIVATE KEY-----");
            File.WriteAllText(Path.Combine(root, "pc", "client.pem"), "cert");
            var store = new FileSecretStore(Path.Combine(root, "secrets"));
            var moved = SecretMigration.Run(store, root, _ => { });
            Eq(3, moved.Count);
            Eq("{\"MsaAccessToken\":\"a\"}", store.Get(SecretStore.XboxTokens)); Eq("live_1", store.Get(SecretStore.LiveKey));
            Eq("-----BEGIN PRIVATE KEY-----", store.Get(SecretStore.PcClientKey));
            True(!File.Exists(Path.Combine(root, "tokens.json")) && !File.Exists(Path.Combine(root, "tokens.json.bak")), "file and copy gone");
            True(File.Exists(Path.Combine(root, "pc", "client.pem")), "the certificate (not secret) stays");
            Eq(0, SecretMigration.Run(store, root, _ => { }).Count, "once");
        }),
        ("Migration: a store that doesn't give it back keeps the file and its copy; a lone copy is used", () =>
        {
            var root = TempRoot();
            File.WriteAllText(Path.Combine(root, "tokens.json"), "tokens");
            Eq(0, SecretMigration.Run(new Lossy(), root, _ => { }).Count);
            Eq("tokens", File.ReadAllText(Path.Combine(root, "tokens.json")));
            True(File.Exists(Path.Combine(root, "tokens.json.bak")), "backup kept until it works");
            // Cut short after the file went: the copy is moved in.
            File.Delete(Path.Combine(root, "tokens.json"));
            var store = new FileSecretStore(Path.Combine(root, "secrets"));
            Eq(1, SecretMigration.Run(store, root, _ => { }).Count);
            Eq("tokens", store.Get(SecretStore.XboxTokens));
            True(!File.Exists(Path.Combine(root, "tokens.json.bak")), "copy gone after");
        }),
        ("PC identity: the private key goes in the secret store, the certificate stays a file", () =>
        {
            var root = TempRoot();
            var store = new FileSecretStore(Path.Combine(root, "secrets"));
            var a = PcIdentity.LoadOrCreate(root, store);
            True(store.Get(SecretStore.PcClientKey)?.Contains("PRIVATE KEY") == true, "key in the store");
            True(!File.Exists(Path.Combine(root, "pc", "client.key")) && File.Exists(Path.Combine(root, "pc", "client.pem")), "no key file");
            var b = PcIdentity.LoadOrCreate(root, store);
            Eq(a.Certificate.Thumbprint, b.Certificate.Thumbprint, "same identity next time");
        }),

        // ---- Expiry ------------------------------------------------------------------------------------------------
        ("Xbox: a refused refresh marks the sign-in Expired (gamertag kept), not signed out", () =>
        {
            var store = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            var fake = new Fake((u, _) => u.Contains("/token") ? (400, """{"error":"invalid_grant","error_description":"AADSTS70000"}""") : (500, "{}"));
            var auth = new XboxAuth(new HttpClient(fake));
            var tokens = new TokenStore(auth, store);
            var account = new XboxAccount(tokens, auth);
            Eq(AccountState.NotConnected, account.State);
            int changes = 0;
            account.Changed += () => changes++;
            tokens.Save(new XboxTokens("at", "rt", DateTimeOffset.UtcNow.AddMinutes(-5)) { Gamertag = "Major Tom" });
            Eq(AccountState.Connected, account.State); Eq("Connected as Major Tom", AccountText.Status(account));
            Eq(1, changes, "one change for connecting");
            tokens.Save(tokens.Load()! with { GsToken = "renewed" });
            Eq(1, changes, "a renewal isn't a change people see");
            bool expired = false;
            try { tokens.GetWebTokenAsync().GetAwaiter().GetResult(); } catch (SignInExpiredException) { expired = true; }
            True(expired, "SignInExpiredException");
            Eq(AccountState.Expired, account.State); Eq("Major Tom", account.UserName);
            Eq("Xbox sign-in expired", AccountText.Status(account));
            True(!tokens.SignedIn && tokens.Expired, "store says expired");
            Eq("", tokens.Load()!.MsaRefreshToken, "tokens dropped");
            Eq(2, changes);
            account.Disconnect();
            Eq(AccountState.NotConnected, account.State);
        }),
        ("Xbox: being offline isn't expiry", () =>
        {
            var store = new FileSecretStore(Path.Combine(TempRoot(), "secrets"));
            var auth = new XboxAuth(new HttpClient(new Fake((_, _) => throw new HttpRequestException("offline"))));
            var tokens = new TokenStore(auth, store);
            tokens.Save(new XboxTokens("at", "rt", DateTimeOffset.UtcNow.AddMinutes(-5)) { Gamertag = "Major Tom" });
            var account = new XboxAccount(tokens, auth);
            account.RefreshAsync().GetAwaiter().GetResult();
            Eq(AccountState.Connected, account.State);
        }),
    ];

    private static string Text(QrCode q) =>
        string.Join("\n", Enumerable.Range(0, q.Size).Select(y => string.Concat(Enumerable.Range(0, q.Size).Select(x => q[x, y] ? '1' : '0'))));

    /// <summary>
    /// A small QR reader written from the standard (not from the encoder): reads and checks the format bits, maps
    /// the fixed patterns, unmasks, reads the zigzag, de-interleaves, checks every block's Reed-Solomon syndromes are
    /// zero, then reads the byte-mode data.
    /// </summary>
    private static class QrDecoder
    {
        public static string Decode(QrCode q)
        {
            int size = q.Size, version = (size - 17) / 4;
            // Format bits (first copy), matched against all 32 valid ones.
            int read = 0;
            for (int i = 0; i <= 5; i++) read |= (q[8, i] ? 1 : 0) << i;
            read |= (q[8, 7] ? 1 : 0) << 6 | (q[8, 8] ? 1 : 0) << 7 | (q[7, 8] ? 1 : 0) << 8;
            for (int i = 9; i < 15; i++) read |= (q[14 - i, 8] ? 1 : 0) << i;
            var (ecc, mask) = Enumerable.Range(0, 32).Select(i => ((QrEcc)(i / 8), i % 8)).Single(f => FormatBch(f.Item1, f.Item2) == read);

            var fixedAt = new bool[size, size];
            void Mark(int x0, int y0, int w, int h) { for (int y = y0; y < y0 + h; y++) for (int x = x0; x < x0 + w; x++) if (x >= 0 && y >= 0 && x < size && y < size) fixedAt[y, x] = true; }
            Mark(0, 0, 9, 9); Mark(size - 8, 0, 8, 9); Mark(0, size - 8, 9, 8); // finders, separators, format
            Mark(6, 0, 1, size); Mark(0, 6, size, 1); // timing
            var align = AlignCentres(version);
            foreach (var ay in align) foreach (var ax in align)
                if (!(ax == 6 && ay == 6 || ax == 6 && ay == align[^1] || ax == align[^1] && ay == 6)) Mark(ax - 2, ay - 2, 5, 5);
            if (version >= 7) { Mark(size - 11, 0, 3, 6); Mark(0, size - 11, 6, 3); }

            var bits = new List<bool>();
            for (int right = size - 1; right >= 1; right -= 2)
            {
                if (right == 6) right = 5;
                bool up = ((right + 1) & 2) == 0;
                for (int v = 0; v < size; v++)
                    for (int j = 0; j < 2; j++)
                    {
                        int x = right - j, y = up ? size - 1 - v : v;
                        if (fixedAt[y, x]) continue;
                        bool m = mask switch
                        {
                            0 => (x + y) % 2 == 0, 1 => y % 2 == 0, 2 => x % 3 == 0, 3 => (x + y) % 3 == 0, 4 => (x / 3 + y / 2) % 2 == 0,
                            5 => x * y % 2 + x * y % 3 == 0, 6 => (x * y % 2 + x * y % 3) % 2 == 0, _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                        };
                        bits.Add(q[x, y] ^ m);
                    }
            }
            int total = bits.Count / 8;
            var all = new byte[total];
            for (int i = 0; i < total * 8; i++) if (bits[i]) all[i >> 3] |= (byte)(0x80 >> (i & 7));

            int blocks = QrCode.EccBlocks[(int)ecc][version], eccLen = QrCode.EccPerBlock[(int)ecc][version];
            int shortBlocks = blocks - total % blocks, shortLen = total / blocks;
            var lens = Enumerable.Range(0, blocks).Select(i => shortLen + (i < shortBlocks ? 0 : 1)).ToArray();
            var parts = lens.Select(l => new List<byte>()).ToArray();
            int k = 0;
            for (int i = 0; i < shortLen + 1 - eccLen; i++) for (int b = 0; b < blocks; b++) if (i < lens[b] - eccLen) parts[b].Add(all[k++]);
            for (int i = 0; i < eccLen; i++) for (int b = 0; b < blocks; b++) parts[b].Add(all[k++]);
            var data = new List<byte>();
            foreach (var p in parts)
            {
                // A valid codeword has the generator's roots 2^0..2^(ecc-1) as its own: every syndrome is zero.
                byte root = 1;
                for (int i = 0; i < eccLen; i++, root = QrCode.GfMul(root, 2))
                {
                    byte s = 0;
                    foreach (var c in p) s = (byte)(QrCode.GfMul(s, root) ^ c);
                    if (s != 0) throw new Exception($"Reed-Solomon syndrome {i} isn't zero");
                }
                data.AddRange(p.Take(p.Count - eccLen));
            }
            int pos = 0;
            int Take(int n) { int v = 0; for (int i = 0; i < n; i++, pos++) v = v << 1 | ((data[pos >> 3] >> (7 - (pos & 7))) & 1); return v; }
            if (Take(4) != 0b0100) throw new Exception("not byte mode");
            int len = Take(version <= 9 ? 8 : 16);
            return Encoding.UTF8.GetString(Enumerable.Range(0, len).Select(_ => (byte)Take(8)).ToArray());
        }

        private static int FormatBch(QrEcc ecc, int mask)
        {
            int d = (ecc switch { QrEcc.L => 1, QrEcc.M => 0, QrEcc.Q => 3, _ => 2 }) << 3 | mask, r = d << 10;
            for (int i = 14; i >= 10; i--) if ((r >> i & 1) != 0) r ^= 0x537 << (i - 10);
            return (d << 10 | r) ^ 0x5412;
        }

        // From the standard's table E.1 for the versions the tests use, else its rule.
        private static int[] AlignCentres(int v) => v switch
        {
            1 => [], 2 => [6, 18], 4 => [6, 26], 9 => [6, 26, 46], 13 => [6, 34, 62], 25 => [6, 32, 58, 84, 110],
            _ => QrCode.AlignmentPositions(v),
        };
    }
}
