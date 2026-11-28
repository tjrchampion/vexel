using System.Net;
using System.Text.Json.Nodes;
using XStream.Core.Config;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>
/// Xbox messages: parsing (hand-written samples shaped like xbox-webapi-python's message models), spotting new
/// messages, polling and backing off, the request a reply makes (no network), and the stream menu's Messages panel.
/// </summary>
static class MessageTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private const string Me = "2533274900000001";

    // GET xblmessaging /network/Xbox/users/me/inbox (contract 1): InboxResponse { primary { conversations [Conversation] } }.
    private const string Inbox = """
        {"primary":{"folder":"Primary","totalCount":5,"unreadCount":2,"conversations":[
          {"timestamp":"2026-11-27T20:00:00.000Z","networkId":"Xbox","type":"OneToOne","conversationId":"c-alex","voiceId":"v1",
           "participants":["2533274900000001","2533274900000003"],"readHorizon":"5","deleteHorizon":"0","isRead":true,"muted":false,"folder":"Primary",
           "lastMessage":{"contentPayload":{"content":{"parts":[{"contentType":"text","version":0,"text":"GG,\nsame time tomorrow"}]}},
             "timestamp":"2026-11-27T20:00:00.000Z","lastUpdateTimestamp":"2026-11-27T20:00:00.000Z","type":"ContentMessage","networkId":"Xbox",
             "conversationType":"OneToOne","conversationId":"c-alex","sender":"2533274900000001","messageId":"m-a1","isDeleted":false,"isServerUpdated":false}},
          {"timestamp":"2026-11-28T09:30:00.000Z","networkId":"Xbox","type":"OneToOne","conversationId":"c-sam","voiceId":"v2",
           "participants":["2533274900000002","2533274900000001"],"isRead":false,"muted":false,"folder":"Primary",
           "lastMessage":{"contentPayload":{"content":{"parts":[{"contentType":"text","version":0,"text":"you on tonight?"}]}},
             "timestamp":"2026-11-28T09:30:00.000Z","type":"ContentMessage","conversationId":"c-sam","sender":"2533274900000002","messageId":"m-s9","isDeleted":false}},
          {"timestamp":"2026-11-28T09:00:00.000Z","type":"OneToOne","conversationId":"c-quiet","participants":["2533274900000001","2533274900000004"],
           "isRead":false,"muted":true,
           "lastMessage":{"contentPayload":{"content":{"parts":[{"contentType":"image","version":0}]}},"timestamp":"2026-11-28T09:00:00.000Z",
             "conversationId":"c-quiet","sender":"2533274900000004","messageId":"m-q1"}},
          {"timestamp":"2026-11-28T09:10:00.000Z","type":"Group","conversationId":"g-1","participants":["2533274900000001","2","3"],"isRead":false,
           "lastMessage":{"contentPayload":{"content":{"parts":[{"contentType":"text","version":0,"text":"group"}]}},"sender":"2","messageId":"m-g1"}},
          {"timestamp":"2026-11-28T09:20:00.000Z","type":"OneToOne","conversationId":"c-jordan","participants":["2533274900000001","2533274900000005"],
           "isRead":false,"muted":false,
           "lastMessage":{"contentPayload":{"content":{"parts":[{"contentType":"gameInvite","version":0,"titleName":"Halo Infinite"}]}},
             "timestamp":"2026-11-28T09:20:00.000Z","type":"ContentMessage","conversationId":"c-jordan","sender":"2533274900000005","messageId":"m-j1"}}
        ]},"folders":[],"safetySettings":{"version":1,"primaryInboxText":"Friends","canUnobscure":true}}
        """;

    // GET …/conversations/users/xuid(x) (contract 1): ConversationResponse { messages [Message] } (newest first here).
    private const string Conversation = """
        {"timestamp":"2026-11-28T09:30:00.000Z","networkId":"Xbox","type":"OneToOne","conversationId":"c-sam","isRead":false,"muted":false,"folder":"Primary",
         "messages":[
          {"contentPayload":{"content":{"parts":[{"contentType":"text","version":0,"text":"you on tonight?"}]}},"timestamp":"2026-11-28T09:30:00.000Z",
           "conversationId":"c-sam","sender":"2533274900000002","messageId":"3","isDeleted":false},
          {"contentPayload":null,"timestamp":"2026-11-28T09:29:00.000Z","conversationId":"c-sam","sender":"2533274900000002","messageId":"2","isDeleted":true},
          {"contentPayload":{"content":{"parts":[{"contentType":"weblink","version":0,"text":"https://example.com/clip"},{"contentType":"voice","version":0}]}},
           "timestamp":"2026-11-27T21:00:00.000Z","conversationId":"c-sam","sender":"2533274900000001","messageId":"1","isDeleted":false},
          {"timestamp":"2026-11-27T20:00:00.000Z","conversationId":"c-sam","sender":"2533274900000002","isDeleted":false}
         ],"continuationToken":null,"voiceId":"v2"}
        """;

    private static ChatInbox Box(params (string conv, string other, string id, string sender, DateTimeOffset at, bool muted)[] items) =>
        new(items.Select(i => new ChatConversation(i.conv, i.other, true, i.muted, new ChatMessage(i.id, i.conv, i.sender, "hi " + i.id, i.at), i.at)).ToList(), items.Length);

    /// <summary>Answers each request with the next reply, and keeps what was asked.</summary>
    private sealed class Fake(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        private int _n;
        public readonly List<(HttpRequestMessage Req, string Body)> Seen = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Seen.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            var r = replies[Math.Min(_n++, replies.Length - 1)];
            r.RequestMessage = request;
            return r;
        }
    }

    private static XboxMessaging Messaging(Fake fake) => new(new HttpClient(fake), _ => Task.FromResult(("XBL3.0 x=1;t", Me)));

    private static StreamOverlay Overlay(out List<string> events)
    {
        var ov = new StreamOverlay("Xbox", new AppSettings(), false, consoleControl: true);
        var log = events = [];
        ov.MessagesOpened += () => log.Add("opened");
        ov.ConversationOpened += x => log.Add("conversation " + x);
        ov.MessageReplyRequested += (x, t) => log.Add($"reply {x} {t}");
        ov.InviteDismissed += id => log.Add("dismiss " + id);
        ov.XboxButtonRequested += () => log.Add("xbox");
        ov.TextTyped += (t, done) => log.Add("console " + t);
        var now = DateTimeOffset.UtcNow;
        ov.SetMessages(new MessagesPanel
        {
            Invites = [new("i1", "5", "Jordan", "Halo Infinite", now.AddMinutes(-2))],
            Threads = [new("2", "Sam", "you on tonight?", now, Unread: true), new("3", "Alex", "You: GG", now.AddHours(-1), Unread: false)],
        });
        return ov;
    }

    private const int Up = 0x40000052, Down = 0x40000051, Left = 0x40000050, Right = 0x4000004F, Enter = 13, Esc = 27;

    public static IEnumerable<(string, Action)> All =>
    [
        ("Messages: the inbox parses one-to-one conversations, newest first, with unread and muted", () =>
        {
            var inbox = XboxMessaging.ParseInbox(JsonNode.Parse(Inbox)!, Me);
            Eq("c-sam,c-jordan,c-quiet,c-alex", string.Join(",", inbox.Conversations.Select(c => c.Id))); // the group chat is left out
            var sam = inbox.Conversations[0];
            Eq("2533274900000002", sam.OtherXuid);
            True(sam.Unread, "Sam's is unread");
            Eq("you on tonight?", sam.Last!.Text);
            var alex = inbox.Conversations.Single(c => c.Id == "c-alex");
            True(!alex.Unread, "read");
            Eq("GG, same time tomorrow", alex.Last!.Text); // one line
            Eq(Me, alex.Last.SenderXuid);
            var quiet = inbox.Conversations.Single(c => c.Id == "c-quiet");
            True(quiet.Muted && quiet.Unread, "muted, unread");
            Eq("Sent a picture", quiet.Last!.Text);
            Eq(2, inbox.UnreadCount); // Sam and Jordan; the muted one doesn't count
            var jordan = inbox.Conversations.Single(c => c.Id == "c-jordan").Last!;
            True(jordan.IsInvite, "an invite");
            Eq("Halo Infinite", jordan.InviteGame);
            Eq("Sent a game invite", jordan.Text);
        }),
        ("Messages: a conversation is oldest first, without deleted or broken messages, and describes what isn't text", () =>
        {
            var list = XboxMessaging.ParseConversation(JsonNode.Parse(Conversation)!);
            Eq("1,3", string.Join(",", list.Select(m => m.Id)));
            Eq("https://example.com/clip Sent a voice message", list[0].Text);
            Eq(new DateTimeOffset(2026, 11, 28, 9, 30, 0, TimeSpan.Zero), list[1].At);
            Eq(0, XboxMessaging.ParseConversation(JsonNode.Parse("{}")!).Count);
            Eq(0, XboxMessaging.ParseInbox(JsonNode.Parse("""{"primary":null}""")!, Me).Conversations.Count);
        }),
        ("Messages: gamertags from the profile service, and the shape print leaves out what people wrote", () =>
        {
            var names = XboxMessaging.ParseGamertags(JsonNode.Parse("""
                {"profileUsers":[{"id":"7","settings":[{"id":"Gamertag","value":"Riley"}]},
                                 {"id":"8","settings":[{"id":"Gamertag","value":"Old"},{"id":"ModernGamertag","value":"Casey"}]},{"settings":[]}]}
                """)!);
            Eq("Riley", names["7"]); Eq("Casey", names["8"]); Eq(2, names.Count);
            string shape = XboxMessaging.Shape(JsonNode.Parse(Inbox))!.ToJsonString();
            True(!shape.Contains("tonight") && !shape.Contains("tomorrow"), "no message text");
            True(shape.Contains("\"contentType\":\"text\"") && shape.Contains("\"contentType\":\"gameInvite\"") && shape.Contains("string(15)"), shape[..200]);
        }),
        ("Messages: new ones are reported once, never the first look's, your own, muted ones or old ones", () =>
        {
            var start = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
            var t = new MessageTracker(start);
            Eq(0, t.Update(Box(("c1", "2", "a", "2", start.AddMinutes(5), false)), Me).Count); // first look: just recorded
            var next = Box(("c1", "2", "b", "2", start.AddMinutes(6), false), ("c2", "3", "c", Me, start.AddMinutes(6), false),
                ("c3", "4", "d", "4", start.AddMinutes(6), true), ("c4", "5", "e", "5", start.AddMinutes(-30), false));
            var fresh = t.Update(next, Me);
            Eq("b", string.Join(",", fresh.Select(f => f.Message.Id)));
            Eq(0, t.Update(next, Me).Count); // the same inbox again: nothing new
            var two = t.Update(Box(("c1", "2", "f", "2", start.AddMinutes(9), false), ("c5", "6", "g", "6", start.AddMinutes(8), false)), Me);
            Eq("g,f", string.Join(",", two.Select(f => f.Message.Id))); // oldest first
            True(MessageTracker.Alert(MessageAlerts.Everyone, false), "everyone");
            True(MessageTracker.Alert(MessageAlerts.Favourites, true) && !MessageTracker.Alert(MessageAlerts.Favourites, false), "favourites only");
            True(!MessageTracker.Alert(MessageAlerts.Off, true), "off");
        }),
        ("Messages: polling waits 30 s, doubles after failures up to 5 minutes, honours Retry-After, and a success resets it", () =>
        {
            Eq(TimeSpan.FromSeconds(30), MessagePoller.Next(0));
            Eq(TimeSpan.FromSeconds(60), MessagePoller.Next(1));
            Eq(TimeSpan.FromSeconds(240), MessagePoller.Next(3));
            Eq(TimeSpan.FromMinutes(5), MessagePoller.Next(9));
            Eq(TimeSpan.FromMinutes(5), MessagePoller.Next(60));
            Eq(TimeSpan.FromSeconds(120), MessagePoller.Next(1, TimeSpan.FromSeconds(120)));
            Eq(TimeSpan.FromSeconds(60), MessagePoller.Next(1, TimeSpan.FromSeconds(5))); // a shorter Retry-After doesn't shorten the backoff
            Eq(TimeSpan.FromMinutes(30), MessagePoller.Next(1, TimeSpan.FromHours(5)));

            // The loop with a pretend clock: fail, fail (throttled for 3 minutes), succeed, then stop.
            var waits = new List<TimeSpan>();
            var cts = new CancellationTokenSource();
            int looks = 0, reported = 0;
            var poller = new MessagePoller();
            poller.RunAsync(_ =>
            {
                looks++;
                return looks switch
                {
                    1 => throw new XboxApiException("Xbox messages (inbox): HTTP 503", 503),
                    2 => throw new XboxThrottledException("Xbox messages (inbox): HTTP 429", TimeSpan.FromMinutes(3)),
                    _ => Task.CompletedTask,
                };
            }, (_, n) => reported = n, cts.Token, (d, _) => { waits.Add(d); if (waits.Count == 4) cts.Cancel(); return Task.CompletedTask; },
                first: TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            Eq("8,60,180,30", string.Join(",", waits.Select(w => w.TotalSeconds)));
            Eq(2, reported);
            Eq(3, looks); // cancelled during the fourth wait
        }),
        ("Messages: a reply posts one text part to the friend's conversation; errors never quote the reply", () =>
        {
            var fake = new Fake(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"messageId":"9","conversationId":"c"}""") });
            Messaging(fake).SendAsync("2533274900000002", "  On my way  ").GetAwaiter().GetResult();
            var (req, body) = fake.Seen.Single();
            Eq(HttpMethod.Post, req.Method);
            Eq("https://xblmessaging.xboxlive.com/network/Xbox/users/me/conversations/users/xuid(2533274900000002)", req.RequestUri!.ToString());
            Eq("1", req.Headers.GetValues("x-xbl-contract-version").Single());
            Eq("XBL3.0 x=1;t", req.Headers.GetValues("Authorization").Single());
            Eq("""{"parts":[{"contentType":"text","version":0,"text":"On my way"}]}""", body);
            Eq(256, XboxMessaging.Clip(new string('a', 300)).Length);
            Eq(255, XboxMessaging.Clip(new string('a', 255) + "👍").Length); // the emoji isn't cut in half

            var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            try { Messaging(new Fake(busy)).SendAsync("2", "x").GetAwaiter().GetResult(); throw new Exception("no throw"); }
            catch (XboxThrottledException ex) { Eq(TimeSpan.FromSeconds(45), ex.RetryAfter); }
            var bad = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"bad text: secret plans"}""") };
            try { Messaging(new Fake(bad)).SendAsync("2", "secret plans").GetAwaiter().GetResult(); throw new Exception("no throw"); }
            catch (XboxApiException ex) { Eq(400, ex.Status); True(!ex.Message.Contains("secret"), ex.Message); }
            try { Messaging(new Fake(bad)).SendAsync("2/../x", "hi").GetAwaiter().GetResult(); throw new Exception("no throw"); }
            catch (ArgumentException) { }
        }),
        ("Messages: an expired sign-in is fetched again once; inbox and conversation calls use contract 1", () =>
        {
            var fake = new Fake(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("") },
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Inbox) });
            int tokens = 0;
            var m = new XboxMessaging(new HttpClient(fake), _ => { tokens++; return Task.FromResult(("XBL3.0 x=1;t", Me)); });
            Eq(4, m.GetInboxAsync().GetAwaiter().GetResult().Conversations.Count);
            Eq(2, tokens);
            Eq(Me, m.MyXuid);
            True(fake.Seen.All(s => s.Req.RequestUri!.ToString() == "https://xblmessaging.xboxlive.com/network/Xbox/users/me/inbox?maxItems=30"), "inbox url");
        }),
        ("Messages: the panel lists invites (not dismissed, not stale), then conversations with your own as \"You:\"", () =>
        {
            var now = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
            var contacts = new MessageContacts(null!, null!, "en-GB");
            contacts.Add("2", "Sam", favourite: true);
            contacts.Add("5", "Jordan");
            var inbox = new ChatInbox([
                new("c1", "2", true, false, new ChatMessage("m1", "c1", "2", "you on tonight?", now.AddMinutes(-1)), now.AddMinutes(-1)),
                new("c2", "5", true, false, new ChatMessage("m2", "c2", "5", "Sent a game invite", now.AddMinutes(-5), "Halo Infinite"), now.AddMinutes(-5)),
                new("c3", "7", false, false, new ChatMessage("m3", "c3", Me, "On my way", now.AddHours(-1)), now.AddHours(-1)),
                new("c4", "8", false, false, new ChatMessage("m4", "c4", "8", "Sent a game invite", now.AddHours(-5), "Old Game"), now.AddHours(-5)),
            ], 2);
            var p = StreamMessages.Build(inbox, contacts, Me, new HashSet<string>(), now);
            Eq("Jordan invited you to Halo Infinite", string.Join("|", p.Invites.Select(i => i.Text)));
            Eq("Sam,Jordan,Someone,Someone", string.Join(",", p.Threads.Select(t => t.Name)));
            Eq("You: On my way", p.Threads[2].Preview);
            Eq("Jordan invited you to Halo Infinite", p.Threads[1].Preview);
            True(p.Threads[0].Favourite && p.Threads[0].Unread, "Sam: favourite, unread");
            Eq(2, p.Unread);
            Eq(0, StreamMessages.Build(inbox, contacts, Me, new HashSet<string> { "m2" }, now).Invites.Count);
        }),
        ("Messages: the panel opens from the Game tab, a conversation opens, and a quick reply goes out (controller)", () =>
        {
            var ov = Overlay(out var log);
            GamepadButtons held = GamepadButtons.None;
            void Press(GamepadButtons b) { ov.OnPad([new GamepadState(0, b, 0, 0, 0, 0, 0, 0)]); ov.OnPad([new GamepadState(0, held, 0, 0, 0, 0, 0, 0)]); }
            ov.OnKey(Esc);
            for (int i = 0; i < 10 && ov.MenuSelection != "Messages…"; i++) Press(GamepadButtons.DPadDown);
            Eq("Messages…", ov.MenuSelection);
            Press(GamepadButtons.A);
            Eq("list", ov.MessagesView);
            Eq("opened", log[0]);
            Eq("Accept on the console", ov.MessagesSelection);
            Press(GamepadButtons.DPadRight); Eq("Dismiss", ov.MessagesSelection);
            Press(GamepadButtons.DPadDown); Eq("Sam", ov.MessagesSelection); // the invite's row, then the conversations
            Press(GamepadButtons.DPadUp); Eq("Accept on the console", ov.MessagesSelection);
            Press(GamepadButtons.DPadDown); Press(GamepadButtons.DPadDown); Eq("Alex", ov.MessagesSelection);
            Press(GamepadButtons.DPadDown); Eq("Back", ov.MessagesSelection);
            Press(GamepadButtons.DPadDown); Eq("Back", ov.MessagesSelection); // stops at the end
            Press(GamepadButtons.RightShoulder); Eq("list", ov.MessagesView); // tabs don't switch under the panel
            Press(GamepadButtons.DPadUp); Press(GamepadButtons.DPadUp); Eq("Sam", ov.MessagesSelection);
            Press(GamepadButtons.A);
            Eq("conversation", ov.MessagesView);
            Eq("conversation 2", log[^1]);
            Eq("On my way", ov.MessagesSelection);
            Press(GamepadButtons.DPadRight); Eq("Can't talk, in a game", ov.MessagesSelection);
            Press(GamepadButtons.A);
            Eq("reply 2 Can't talk, in a game", log[^1]);
            Press(GamepadButtons.B); Eq("list", ov.MessagesView); Eq("Sam", ov.MessagesSelection); // back on the conversation it came from
            Press(GamepadButtons.B); Eq("", ov.MessagesView);
            True(ov.MenuOpen, "B from the list goes back to the menu");
            Eq("Messages…", ov.MenuSelection);
        }),
        ("Messages: Type a reply uses the typing bar, and Enter sends to the friend, not the console (keyboard)", () =>
        {
            var ov = Overlay(out var log);
            ov.OpenMessagesPanel("2");
            Eq("conversation", ov.MessagesView);
            for (int i = 0; i < StreamOverlay.QuickReplies.Length; i++) ov.OnKey(Right);
            Eq("Type a reply…", ov.MessagesSelection);
            ov.OnKey(Enter);
            True(!ov.MenuOpen && ov.Typing, "typing bar up, menu closed");
            Eq("Sam", ov.ReplyingTo);
            ov.OnText("be there in 5");
            ov.OnKey(8); // Backspace
            ov.OnText("5 ");
            ov.OnKey(Enter);
            Eq("reply 2 be there in 5", log[^1]);
            True(!log.Any(l => l.StartsWith("console")), "nothing typed on the console");
            True(!ov.Typing && ov.ReplyingTo is null, "closed");
            // Esc closes without sending; typing on the console afterwards goes to the console again.
            ov.StartReply("3", "Alex"); ov.OnText("nope"); ov.OnKey(Esc);
            Eq("reply 2 be there in 5", log.Last(l => l.StartsWith("reply")));
            ov.StartTyping(); ov.OnText("x");
            Eq("console x", log[^1]);
        }),
        ("Messages: an invite's Accept presses the Xbox button (the guide has it); Dismiss removes it", () =>
        {
            var ov = Overlay(out var log);
            ov.OpenMessagesPanel();
            ov.OnKey(Right); ov.OnKey(Enter);
            Eq("dismiss i1", log[^1]);
            Eq("Sam", ov.MessagesSelection); // the invite's gone: the first conversation is picked
            ov.OnKey(Esc); // Esc closes the menu (and the panel with it)
            var ov2 = Overlay(out var log2);
            ov2.OpenMessagesPanel();
            ov2.OnKey(Enter);
            Eq("xbox", log2[^1]);
            True(!ov2.MenuOpen, "the menu closes for the guide");
            ov2.OnKey(Esc); Eq("Resume", ov2.MenuSelection); // reopening starts at the top, not in the panel
            Eq("", ov2.MessagesView);
        }),
    ];
}
