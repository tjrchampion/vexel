using XStream.Core.Config;
using XStream.Core.Xbox;

namespace XStream.Player;

/// <summary>
/// Xbox messages during a stream. The stream looks at the inbox itself (it has the same sign-in as the launcher, as
/// the achievement pop-ups do), about every 30 s, backing off on errors. New messages from friends pop up over the
/// game (per the Message alerts setting); the stream menu's Messages panel lists conversations and sends replies.
/// Logs say what happened, never what anyone wrote.
/// </summary>
public sealed class StreamMessages(XboxMessaging messaging, MessageContacts contacts)
{
    /// <summary>Invites older than this aren't offered (the game session has most likely moved on).</summary>
    public static readonly TimeSpan InviteFor = TimeSpan.FromHours(2);

    private readonly MessagePoller _poller = new();
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private ChatInbox? _inbox;
    private volatile bool _wanted;

    public void Start(StreamOverlay overlay, Func<AppSettings> settings, Action<string>? log, CancellationToken ct)
    {
        var tracker = new MessageTracker(DateTimeOffset.UtcNow);
        string Me() => messaging.MyXuid ?? "";
        overlay.MessagesOpened += () => { _wanted = true; _poller.Poke(); };
        overlay.InviteDismissed += id => { lock (_dismissed) _dismissed.Add(id); Show(overlay); };
        overlay.ConversationOpened += xuid => _ = LoadConversationAsync(overlay, xuid, ct);
        overlay.MessageReplyRequested += (xuid, text) => _ = ReplyAsync(overlay, xuid, text, log, ct);

        new Thread(() =>
        {
            try
            {
                _poller.RunAsync(async c =>
                {
                    // Alerts off and the panel never opened: nothing to look for.
                    if (settings().MessageAlerts == MessageAlerts.Off && !_wanted) return;
                    var inbox = await messaging.GetInboxAsync(ct: c);
                    await contacts.ResolveAsync(inbox, c);
                    bool first = _inbox is null;
                    _inbox = inbox;
                    var fresh = tracker.Update(inbox, Me());
                    if (first) log?.Invoke($"Messages: watching ({inbox.Conversations.Count} conversations, {inbox.UnreadCount} unread)");
                    Show(overlay);
                    var alerts = settings().MessageAlerts;
                    foreach (var (conv, m) in fresh)
                    {
                        var (name, fav) = contacts.Get(conv.OtherXuid);
                        if (!MessageTracker.Alert(alerts, fav)) continue;
                        log?.Invoke(m.IsInvite ? "Messages: new invite" : "Messages: new message");
                        overlay.ShowMessageToast(name, m.IsInvite ? Invite(conv, m, name).Text : m.Text);
                        if (fresh.Count > 1) await Task.Delay(TimeSpan.FromSeconds(5), c);
                    }
                }, (ex, failures) =>
                {
                    // The first failure, then every tenth: the reason is the call and HTTP status only.
                    if (failures == 1 || failures % 10 == 0) log?.Invoke("Messages: " + ex.Message.Split('\n')[0]);
                    if (_inbox is null) overlay.SetMessages(new MessagesPanel { Problem = Problem(ex) });
                }, ct, first: TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) { }
        }) { IsBackground = true, Name = "xstream-messages" }.Start();
    }

    private void Show(StreamOverlay overlay)
    {
        if (_inbox is not { } inbox) return;
        HashSet<string> dismissed;
        lock (_dismissed) dismissed = [.. _dismissed];
        overlay.SetMessages(Build(inbox, contacts, messaging.MyXuid ?? "", dismissed, DateTimeOffset.UtcNow));
    }

    /// <summary>What the panel shows for this inbox: invites (newest first, not dismissed, not stale), then conversations.</summary>
    public static MessagesPanel Build(ChatInbox inbox, MessageContacts contacts, string me, IReadOnlySet<string> dismissed, DateTimeOffset now)
    {
        var threads = new List<MessageThread>();
        var invites = new List<MessageInvite>();
        foreach (var c in inbox.Conversations)
        {
            var (name, fav) = contacts.Get(c.OtherXuid);
            var m = c.Last;
            bool mine = m is not null && m.SenderXuid == me;
            string preview = m is null ? "" : m.IsInvite && !mine ? Invite(c, m, name).Text : (mine ? "You: " : "") + m.Text;
            threads.Add(new MessageThread(c.OtherXuid, name, preview, c.At, c.Unread, fav));
            if (m is { IsInvite: true } && !mine && !dismissed.Contains(m.Id) && now - m.At < InviteFor) invites.Add(Invite(c, m, name));
        }
        return new MessagesPanel { Threads = threads, Invites = invites.OrderByDescending(i => i.At).ToList() };
    }

    private static MessageInvite Invite(ChatConversation c, ChatMessage m, string name) => new(m.Id, c.OtherXuid, name, m.InviteGame ?? "", m.At);

    private async Task LoadConversationAsync(StreamOverlay overlay, string xuid, CancellationToken ct)
    {
        try
        {
            var list = await messaging.GetConversationAsync(xuid, ct: ct);
            string me = messaging.MyXuid ?? "";
            overlay.SetConversation(xuid, list.TakeLast(12).Select(m => new MessageLine(m.IsInvite ? "Game invite" + (m.InviteGame is { Length: > 0 } g ? ": " + g : "") : m.Text,
                m.SenderXuid == me, m.At)).ToList());
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { overlay.SetConversation(xuid, null, Problem(ex)); }
    }

    private async Task ReplyAsync(StreamOverlay overlay, string xuid, string text, Action<string>? log, CancellationToken ct)
    {
        string name = contacts.Get(xuid).Name;
        try
        {
            await messaging.SendAsync(xuid, text, ct);
            log?.Invoke("Messages: reply sent");
            overlay.ShowToast($"Sent to {name}", 2000);
            await LoadConversationAsync(overlay, xuid, ct);
            _poller.Poke();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log?.Invoke("Messages: reply failed: " + ex.Message.Split('\n')[0]);
            overlay.ShowToast($"Couldn't send to {name}. {Problem(ex)}", 5000, ToastKind.Bad);
        }
    }

    /// <summary>A short reason for the panel or a toast.</summary>
    public static string Problem(Exception ex) => ex switch
    {
        HttpRequestException or TaskCanceledException => "You seem to be offline.",
        XboxThrottledException => "Xbox Live is busy. Trying again shortly.",
        XboxApiException { Status: 403 } => "Xbox Live won't share your messages with Vexel. Check the privacy settings on xbox.com.",
        XboxApiException { Status: >= 500 } => "Xbox Live isn't answering right now.",
        ArgumentException => "Nothing to send.",
        _ => "Couldn't reach Xbox messages.",
    };
}
