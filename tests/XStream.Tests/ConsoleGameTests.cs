using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>
/// Starting a game on the console from Vexel: the installed list, the "Your games" merge, and the
/// check / wake / wait / launch flow against a pretend remote-control service (recorded JSON, no network).
/// </summary>
static class ConsoleGameTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    // installedApps as xbox-webapi-python's InstalledPackage model describes it (camelCase on the wire).
    private const string Installed = """
        {"status":{"errorCode":"OK","errorMessage":null},"result":[
          {"oneStoreProductId":"9NKX70BBCDRN","titleId":1659804324,"aumid":"x!Game","lastActiveTime":"2026-11-20T19:00:00Z","isGame":true,
           "name":"Forza Horizon 5","contentType":"Game","instanceId":"a","storageDeviceId":"s","uniqueId":"u1","legacyProductId":null,
           "version":1,"sizeInBytes":100,"installTime":"2026-01-01T00:00:00Z","updateTime":null,"parentId":null},
          {"oneStoreProductId":"9NBLGGH4R315","titleId":219630713,"lastActiveTime":"2026-10-01T10:00:00Z","isGame":true,"name":"Halo Infinite","contentType":"Game","parentId":null},
          {"oneStoreProductId":"9P2N57MC619K","titleId":1776474418,"isGame":true,"name":"Another Game","contentType":"Game","parentId":null},
          {"oneStoreProductId":"9NKX70BBCDRN","titleId":1659804324,"isGame":true,"name":"Forza Horizon 5","contentType":"Game","parentId":null},
          {"oneStoreProductId":"9WZDNCRFJ3TJ","titleId":327370029,"isGame":false,"name":"Netflix","contentType":"App","parentId":null},
          {"oneStoreProductId":"9PCX0DLC0001","titleId":1659804324,"isGame":true,"name":"Forza Horizon 5: Expansion","contentType":"Durable","parentId":"9NKX70BBCDRN"},
          {"oneStoreProductId":null,"titleId":null,"isGame":false,"name":"Kodi 18.5","contentType":"App","parentId":null}
        ]}
        """;

    private const string Devices = """
        {"status":{"errorCode":"OK","errorMessage":null},"result":[
          {"id":"F4000ABC","name":"Living Room","consoleType":"XboxSeriesX","powerState":"POWER","consoleStreamingEnabled":true,"remoteManagementEnabled":REMOTE}]}
        """;

    private static string DevicesJson(string power, bool remote = true) =>
        Devices.Replace("POWER", power).Replace("REMOTE", remote ? "true" : "false");

    private const string CommandOk = """{"result":null,"uiText":null,"destination":"Xbox","opId":"op1","status":{"errorCode":"OK","errorMessage":null}}""";

    /// <summary>Answers each request from the script (path, body) -> (status, json) and keeps what was sent.</summary>
    private sealed class FakeXccs(Func<string, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public readonly List<(string Method, string Path, string Body, HttpRequestMessage Req)> Sent = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            string path = request.RequestUri!.PathAndQuery;
            Sent.Add((request.Method.Method, path, body, request));
            var (status, json) = answer(path, body);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
        public IEnumerable<string> Commands => Sent.Where(s => s.Path == "/commands").Select(s => JsonNode.Parse(s.Body)!["command"]!.GetValue<string>());
    }

    private static (XboxConsoleControl Control, FakeXccs Fake) Make(Func<string, string, (HttpStatusCode, string)> answer)
    {
        var fake = new FakeXccs(answer);
        var control = new XboxConsoleControl(new HttpClient(fake), _ => Task.FromResult("XBL3.0 x=uhs;secret"), (_, _) => Task.CompletedTask);
        return (control, fake);
    }

    private static ConsoleCommandException Fails(Func<Task> run)
    {
        try { run().GetAwaiter().GetResult(); }
        catch (ConsoleCommandException ex) { return ex; }
        throw new Exception("expected a ConsoleCommandException");
    }

    private static readonly IReadOnlyList<LibraryGame> Recent =
    [
        new("219630713", "Halo Infinite", "https://img/halo.jpg", null, new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero), "9NBLGGH4R315"),
        new("1659804324", "Forza Horizon 5", "https://img/fh5.jpg", null, new DateTimeOffset(2026, 11, 25, 18, 0, 0, TimeSpan.Zero), "9NKX70BBCDRN"),
        new("999", "Not Installed Here", "https://img/x.jpg", null, new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero), "9XXXXXXXXXXX"),
    ];

    public static IEnumerable<(string, Action)> All =>
    [
        ("Your games: installed list keeps add-on parents, app flags and last-used times", () =>
        {
            var apps = XboxConsoleControl.ParseInstalled(JsonNode.Parse(Installed)!);
            Eq(7, apps.Count);
            Eq("1659804324", apps[0].TitleId);
            True(apps[0].IsGame && !apps[4].IsGame, "isGame read");
            Eq(new DateTimeOffset(2026, 11, 20, 19, 0, 0, TimeSpan.Zero), apps[0].LastActive);
            Eq("9NKX70BBCDRN", apps[5].ParentId);
            Eq("", apps[6].ProductId);
        }),
        ("Your games: installed games only, recently played first, then by name; no apps, add-ons or doubles", () =>
        {
            var games = ConsoleGames.Merge(XboxConsoleControl.ParseInstalled(JsonNode.Parse(Installed)!), Recent);
            Eq("Halo Infinite|Forza Horizon 5|Another Game", string.Join("|", games.Select(g => g.Name)));
            Eq("https://img/halo.jpg", games[0].HeroUrl);
            Eq("9NKX70BBCDRN", games[1].ProductId);
            Eq<string?>(null, games[2].HeroUrl); // never played: the app looks its art up separately
            Eq<DateTimeOffset?>(null, games[2].LastPlayed);
        }),
        ("Your games: an installed 'app' the account has played as a game still shows", () =>
        {
            var installed = new List<InstalledApp> { new("9OLDGAME0001", "123", "Old Game", IsGame: false) };
            var recent = new List<LibraryGame> { new("123", "Old Game", "https://img/old.jpg", null, DateTimeOffset.UtcNow, null) };
            Eq(1, ConsoleGames.Merge(installed, recent).Count);
            Eq(0, ConsoleGames.Merge(installed, []).Count);
        }),
        ("Your games: finding an installed game by product id or title id, never an add-on", () =>
        {
            var apps = XboxConsoleControl.ParseInstalled(JsonNode.Parse(Installed)!);
            Eq("Halo Infinite", ConsoleGames.Find(apps, "9nblggh4r315")?.Name);
            Eq("Halo Infinite", ConsoleGames.Find(apps, "219630713")?.Name);
            Eq<InstalledApp?>(null, ConsoleGames.Find(apps, "9PCX0DLC0001"));
            Eq<InstalledApp?>(null, ConsoleGames.Find(apps, "9XXXXXXXXXXX"));
        }),
        ("Start a game: a sleeping console is woken, waited for, then the game launched", () =>
        {
            int polls = 0;
            var (control, fake) = Make((path, body) => path switch
            {
                var p when p.StartsWith("/lists/devices") => (HttpStatusCode.OK, DevicesJson(polls++ < 2 ? "ConnectedStandby" : "On")),
                var p when p.StartsWith("/lists/installedApps") => (HttpStatusCode.OK, Installed),
                _ => (HttpStatusCode.OK, CommandOk),
            });
            var progress = new List<string>();
            control.StartGameAsync("F4000ABC", "9NBLGGH4R315", progress.Add).GetAwaiter().GetResult();
            Eq("WakeUp|ActivateApplicationWithOneStoreProductId", string.Join("|", fake.Commands));
            Eq("Waking Living Room|Starting the game", string.Join("|", progress));
            Eq("/lists/installedApps?deviceId=F4000ABC", fake.Sent[1].Path);
            var launch = JsonNode.Parse(fake.Sent.Last().Body)!;
            Eq("Shell", launch["type"]!.GetValue<string>());
            Eq("F4000ABC", launch["linkedXboxId"]!.GetValue<string>());
            Eq("9NBLGGH4R315", launch["parameters"]![0]!["oneStoreProductId"]!.GetValue<string>());
            var req = fake.Sent.Last().Req;
            Eq("4", req.Headers.GetValues("x-xbl-contract-version").Single());
            Eq("RemoteManagement", req.Headers.GetValues("skillplatform").Single());
        }),
        ("Start a game: a console that's already on gets the launch straight away", () =>
        {
            var (control, fake) = Make((path, _) => path.StartsWith("/lists/devices") ? (HttpStatusCode.OK, DevicesJson("On"))
                : path.StartsWith("/lists/installedApps") ? (HttpStatusCode.OK, Installed) : (HttpStatusCode.OK, CommandOk));
            control.StartGameAsync("F4000ABC", "9NKX70BBCDRN").GetAwaiter().GetResult();
            Eq("ActivateApplicationWithOneStoreProductId", string.Join("|", fake.Commands));
        }),
        ("Start a game: remote features off says so and sends nothing", () =>
        {
            var (control, fake) = Make((path, _) => (HttpStatusCode.OK, path.StartsWith("/lists/devices") ? DevicesJson("On", remote: false) : CommandOk));
            var ex = Fails(() => control.StartGameAsync("F4000ABC", "9NBLGGH4R315"));
            Eq("RemoteManagementDisabled", ex.Code);
            True(ex.Message.Contains("Remote features"), ex.Message);
            Eq(0, fake.Commands.Count());
        }),
        ("Start a game: one that isn't installed is refused before waking (it would only open the Store)", () =>
        {
            var (control, fake) = Make((path, _) => path.StartsWith("/lists/devices") ? (HttpStatusCode.OK, DevicesJson("ConnectedStandby"))
                : path.StartsWith("/lists/installedApps") ? (HttpStatusCode.OK, Installed) : (HttpStatusCode.OK, CommandOk));
            var ex = Fails(() => control.StartGameAsync("F4000ABC", "9XXXXXXXXXXX"));
            Eq("NotInstalled", ex.Code);
            Eq("That game isn't installed on Living Room.", ex.Message);
            Eq(0, fake.Commands.Count());
        }),
        ("Start a game: a console not on the remote list, or one that never wakes, gets a plain reason", () =>
        {
            var (control, _) = Make((path, _) => (HttpStatusCode.OK, path.StartsWith("/lists/devices") ? DevicesJson("On") : Installed));
            Eq("NotFound", Fails(() => control.StartGameAsync("SOMEOTHER", "9NBLGGH4R315")).Code);

            var (sleepy, fake) = Make((path, _) => path.StartsWith("/lists/devices") ? (HttpStatusCode.OK, DevicesJson("ConnectedStandby"))
                : path.StartsWith("/lists/installedApps") ? (HttpStatusCode.OK, Installed) : (HttpStatusCode.OK, CommandOk));
            var ex = Fails(() => sleepy.StartGameAsync("F4000ABC", "9NBLGGH4R315"));
            Eq("WakeTimeout", ex.Code);
            True(ex.Message.Contains("Sleep"), ex.Message);
            Eq("WakeUp", string.Join("|", fake.Commands)); // no launch at a console that isn't there
            Eq(21, fake.Sent.Count(s => s.Path.StartsWith("/lists/devices"))); // first look + 60 s of 3 s checks
        }),
        ("Start a game: a just-woken console that refuses the launch once is asked again", () =>
        {
            int launches = 0;
            var (control, fake) = Make((path, body) =>
            {
                if (path.StartsWith("/lists/devices")) return (HttpStatusCode.OK, DevicesJson("On"));
                if (path.StartsWith("/lists/installedApps")) return (HttpStatusCode.InternalServerError, "{}"); // can't list: go ahead anyway
                return launches++ == 0
                    ? (HttpStatusCode.OK, """{"status":{"errorCode":"XboxDataNotFound","errorMessage":null}}""")
                    : (HttpStatusCode.OK, CommandOk);
            });
            control.StartGameAsync("F4000ABC", "9NBLGGH4R315").GetAwaiter().GetResult();
            Eq(2, fake.Commands.Count());
        }),
        ("Start a game: a refusal after three tries comes back as the console's reason", () =>
        {
            var (control, fake) = Make((path, _) => path.StartsWith("/lists/devices") ? (HttpStatusCode.OK, DevicesJson("On"))
                : path.StartsWith("/lists/installedApps") ? (HttpStatusCode.OK, Installed)
                : (HttpStatusCode.OK, """{"status":{"errorCode":"XboxDataNotFound","errorMessage":null}}"""));
            var ex = Fails(() => control.StartGameAsync("F4000ABC", "9NBLGGH4R315"));
            Eq("XboxDataNotFound", ex.Code);
            Eq("The console isn't reachable right now.", ex.Message);
            Eq(3, fake.Commands.Count());
            True(!ex.Message.Contains("secret"), "no token in the message");
        }),
        ("Shortcut options for a game round-trip through LaunchArgs", () =>
        {
            string opts = LaunchArgs.ForGame("Living Room", "9NBLGGH4R315");
            Eq("--stream \"Living Room\" --game 9NBLGGH4R315", opts);
            Eq(new LaunchArgs(true, "Living Room", "9NBLGGH4R315", null), LaunchArgs.Parse(["--stream", "Living Room", "--game", "9NBLGGH4R315"]));
        }),
    ];
}
