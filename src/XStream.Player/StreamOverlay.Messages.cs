using SkiaSharp;
using XStream.Core.Xbox;

namespace XStream.Player;

/// <summary>A conversation in the stream's Messages panel.</summary>
/// <param name="Preview">The newest message, on one line ("You: On my way" when it's yours).</param>
public sealed record MessageThread(string Xuid, string Name, string Preview, DateTimeOffset At, bool Unread, bool Favourite = false);

/// <summary>A game invite from a friend ("Sam invited you to Halo Infinite").</summary>
public sealed record MessageInvite(string Id, string Xuid, string Name, string Game, DateTimeOffset At)
{
    public string Text => Game.Length > 0 ? $"{Name} invited you to {Game}" : $"{Name} invited you to play";
}

/// <summary>One message in an open conversation.</summary>
public sealed record MessageLine(string Text, bool FromMe, DateTimeOffset At);

/// <summary>What the Messages panel lists.</summary>
public sealed record MessagesPanel
{
    public IReadOnlyList<MessageThread> Threads { get; init; } = [];
    public IReadOnlyList<MessageInvite> Invites { get; init; } = [];
    /// <summary>Still looking at the inbox for the first time.</summary>
    public bool Loading { get; init; }
    /// <summary>Why the inbox can't be shown ("You seem to be offline"), or null.</summary>
    public string? Problem { get; init; }
    public int Unread => Threads.Count(t => t.Unread);
}

/// <summary>
/// Xbox messages in the stream. A small card at the top right when a friend writes ("Sam: you on tonight?"), gone
/// after a few seconds. "Messages…" on the Game tab opens a panel: invites (Accept on the console, which opens the
/// guide where the invite is, or Dismiss), then conversations. Opening one shows its recent messages with quick
/// replies, and "Type a reply…", which uses the typing bar (the reply goes to the friend, not the console).
/// </summary>
public sealed partial class StreamOverlay
{
    /// <summary>The quick replies, in the order they're offered.</summary>
    public static readonly string[] QuickReplies = ["On my way", "Can't talk, in a game", "5 minutes", "👍"];

    private bool _mOpen;
    private int _mSel;
    private string? _mThread;                  // the open conversation's xuid; null: the list
    private MessagesPanel _mPanel = new() { Loading = true };
    private (string Xuid, IReadOnlyList<MessageLine>? Lines, string? Problem) _mLines;
    private (string Xuid, string Name)? _replyTo; // the typing bar is a reply to this friend
    private (string Name, string Text)? _mToast;
    private double _mToastUntilMs;
    private readonly List<(SKRect rect, int action)> _mHits = [];
    private SKRect _mPanelRect;

    /// <summary>"Messages…" chosen: look at the inbox now.</summary>
    public event Action? MessagesOpened;
    /// <summary>A conversation was opened (the friend's xuid): fetch its recent messages.</summary>
    public event Action<string>? ConversationOpened;
    /// <summary>A reply to send (the friend's xuid, the text): a quick reply or one typed.</summary>
    public event Action<string, string>? MessageReplyRequested;
    /// <summary>An invite dismissed (its id): don't show it again.</summary>
    public event Action<string>? InviteDismissed;

    /// <summary>The inbox (any thread).</summary>
    public void SetMessages(MessagesPanel panel) { lock (_gate) { _mPanel = panel; _dirty = true; } }

    /// <summary>The open conversation's messages (oldest first), null while loading, or why they can't be shown.</summary>
    public void SetConversation(string xuid, IReadOnlyList<MessageLine>? lines, string? problem = null)
    {
        lock (_gate) { _mLines = (xuid, lines, problem); _dirty = true; }
    }

    /// <summary>A new message over the game, for a few seconds ("Sam" / "you on tonight?"). Any thread.</summary>
    public void ShowMessageToast(string name, string text, double ms = 5000)
    {
        lock (_gate) { _mToast = (name, XboxMessaging.OneLine(text)); _mToastUntilMs = Now + ms; _dirty = true; }
    }

    private bool MessageToastShown => _mToastUntilMs > 0;
    private bool MessageToastExpired => _mToastUntilMs > 0 && Now >= _mToastUntilMs;

    /// <summary>Open the menu straight on the Messages panel, or on one conversation (testing and screenshots).</summary>
    public void OpenMessagesPanel(string? xuid = null)
    {
        lock (_gate) { _menu = true; _barUntilMs = 0; ResetMenu(); }
        OpenMessages();
        if (xuid is not null) OpenThread(xuid);
    }

    /// <summary>"list", "conversation", or "" when the panel isn't open (tests).</summary>
    public string MessagesView { get { lock (_gate) return !_menu || !_mOpen ? "" : _mThread is null ? "list" : "conversation"; } }
    /// <summary>The selected button's label in the panel (tests).</summary>
    public string MessagesSelection
    {
        get
        {
            lock (_gate)
            {
                var acts = MActions();
                return acts.Count == 0 ? "" : MLabel(acts[Math.Clamp(_mSel, 0, acts.Count - 1)]);
            }
        }
    }
    /// <summary>Who the typing bar is replying to (null: it types on the console, or isn't open).</summary>
    public string? ReplyingTo { get { lock (_gate) return _replyTo?.Name; } }

    private bool MessagesOpen { get { lock (_gate) return _mOpen; } }

    private string? MessagesValue()
    {
        int n;
        lock (_gate) n = _mPanel.Unread + _mPanel.Invites.Count;
        return n > 0 ? $"{n} new" : null;
    }

    private void OpenMessages()
    {
        lock (_gate) { _mOpen = true; _mThread = null; _mSel = 0; _dirty = true; }
        MessagesOpened?.Invoke();
    }

    private void OpenThread(string xuid)
    {
        lock (_gate)
        {
            _mThread = xuid; _mSel = 0; _dirty = true;
            if (_mLines.Xuid != xuid) _mLines = (xuid, null, null);
        }
        ConversationOpened?.Invoke(xuid);
    }

    /// <summary>B in the panel: a conversation goes back to the list, the list to the menu. False when the panel isn't open.</summary>
    private bool MessagesBack()
    {
        lock (_gate)
        {
            if (!_mOpen) return false;
            if (_mThread is { } open)
            {
                _mThread = null;
                _mSel = Math.Max(0, MActions().IndexOf(ActThread + _mPanel.Threads.ToList().FindIndex(t => t.Xuid == open)));
            }
            else _mOpen = false;
            _dirty = true;
            return true;
        }
    }

    // Actions. The list: Accept and Dismiss for each invite, each conversation, Back. A conversation: the quick
    // replies, Type a reply, Back.
    private const int MActBack = 1, MActType = 2, ActAccept = 1000, ActDismiss = 1500, ActThread = 2000, ActQuick = 3000;

    // Call holding _gate.
    private List<int> MActions()
    {
        var a = new List<int>();
        if (_mThread is null)
        {
            for (int i = 0; i < _mPanel.Invites.Count; i++) a.AddRange([ActAccept + i, ActDismiss + i]);
            for (int i = 0; i < _mPanel.Threads.Count; i++) a.Add(ActThread + i);
        }
        else
        {
            for (int i = 0; i < QuickReplies.Length; i++) a.Add(ActQuick + i);
            a.Add(MActType);
        }
        a.Add(MActBack);
        return a;
    }

    // Call holding _gate.
    private string MLabel(int act) => act switch
    {
        MActBack => "Back",
        MActType => "Type a reply…",
        >= ActQuick => QuickReplies[act - ActQuick],
        >= ActThread => _mPanel.Threads[act - ActThread].Name,
        >= ActDismiss => "Dismiss",
        _ => "Accept on the console",
    };

    private bool MessagesMove(int d)
    {
        lock (_gate)
        {
            if (!_mOpen) return false;
            var acts = MActions();
            int n = acts.Count, cur = Math.Clamp(_mSel, 0, n - 1);
            if (_mThread is null)
            {
                // Up and down go row by row: an invite's two buttons are one row.
                int Row(int act) => act is >= ActAccept and < ActThread ? (act - ActAccept) % 500 : act >= ActThread ? 1000 + act : int.MaxValue;
                int row = Row(acts[cur]), next = cur;
                do next += d; while (next >= 0 && next < n && Row(acts[next]) == row);
                if (next < 0 || next >= n) next = d < 0 ? 0 : n - 1;
                if (acts[next] is >= ActDismiss and < ActThread) next--; // land on Accept, the row's first button
                _mSel = Math.Clamp(next, 0, n - 1);
            }
            else _mSel = ((cur + d) % n + n) % n;
            _dirty = true;
            return true;
        }
    }

    private bool MessagesChange(int dir, bool activate)
    {
        int act;
        lock (_gate)
        {
            if (!_mOpen) return false;
            var acts = MActions();
            act = acts[Math.Clamp(_mSel, 0, acts.Count - 1)];
            if (!activate)
            {
                // Left / right: along an invite's buttons, or the quick replies; nothing on a conversation row.
                if (act is >= ActAccept and < ActThread || _mThread is not null)
                    _mSel = Math.Clamp(_mSel + dir, 0, acts.Count - 1);
                _dirty = true;
                return true;
            }
        }
        MRun(act);
        return true;
    }

    private void MRun(int act)
    {
        string? thread = null, reply = null, dismissed = null, replyXuid = null, replyName = null;
        bool accept = false, type = false;
        lock (_gate)
        {
            switch (act)
            {
                case MActBack: break;
                case MActType:
                    replyXuid = _mThread; replyName = _mPanel.Threads.FirstOrDefault(t => t.Xuid == _mThread)?.Name ?? "your friend";
                    type = true;
                    break;
                case >= ActQuick: reply = QuickReplies[act - ActQuick]; replyXuid = _mThread; break;
                case >= ActThread: thread = _mPanel.Threads[act - ActThread].Xuid; break;
                case >= ActDismiss:
                    var inv = _mPanel.Invites[act - ActDismiss];
                    dismissed = inv.Id;
                    _mPanel = _mPanel with { Invites = _mPanel.Invites.Where(i => i.Id != inv.Id).ToList() };
                    _mSel = 0; _dirty = true;
                    break;
                default: accept = true; break;
            }
        }
        if (act == MActBack) MessagesBack();
        else if (thread is not null) OpenThread(thread);
        else if (dismissed is not null) InviteDismissed?.Invoke(dismissed);
        else if (accept)
        {
            // Invites can't be accepted from here: the guide on the console has it, at the top of its notifications.
            CloseMenu();
            XboxButtonRequested?.Invoke();
            ShowToast("Accept the invite in the guide on your console", 4000);
        }
        else if (reply is not null && replyXuid is not null)
        {
            MessageReplyRequested?.Invoke(replyXuid, reply);
            lock (_gate)
            {
                // Show it straight away; the conversation refreshes once it's sent.
                if (_mLines.Xuid == replyXuid && _mLines.Lines is { } lines)
                    _mLines = (replyXuid, lines.Append(new MessageLine(reply, true, DateTimeOffset.UtcNow)).ToList(), null);
                _dirty = true;
            }
        }
        else if (type && replyXuid is not null) StartReply(replyXuid, replyName!);
    }

    /// <summary>The typing bar, as a reply to this friend (Enter sends, Esc or B closes).</summary>
    public void StartReply(string xuid, string name)
    {
        lock (_gate) { _typing = ""; _replyTo = (xuid, name); _menu = false; _barUntilMs = 0; _dirty = true; }
        TouchKeyboardWanted?.Invoke();
    }

    /// <summary>
    /// Typing a reply: Enter sends it to the friend (not the console), Esc closes. True when the typing bar was a reply.
    /// Called by the typing keys once they've updated the text.
    /// </summary>
    private bool ReplyTyped((string Xuid, string Name)? reply, string? now, bool done, bool cancel)
    {
        if (reply is not { } r) return false;
        if (done && now is { } text && text.Trim().Length > 0) MessageReplyRequested?.Invoke(r.Xuid, text.Trim());
        else if (cancel || done) ShowToast("Reply closed", 1500);
        return true;
    }

    /// <summary>Taps while the panel is open. True when handled here.</summary>
    private bool MessagesClick(int x, int y)
    {
        int act = -1;
        lock (_gate)
        {
            if (!_menu || !_mOpen) return false;
            var acts = MActions();
            foreach (var (r, a) in _mHits)
                if (r.Contains(x, y)) { act = a; _mSel = Math.Max(0, acts.IndexOf(a)); _dirty = true; break; }
            if (act < 0)
            {
                if (!_mPanelRect.Contains(x, y)) { _menu = false; _dirty = true; } // tap outside closes
                return true;
            }
        }
        MRun(act);
        return true;
    }

    // ---- Drawing ---------------------------------------------------------------------------------------

    private static readonly SKColor Mine = new(0x1F, 0x4D, 0x3A);

    private void DrawMessages(SKCanvas c)
    {
        MessagesPanel p;
        string? open;
        int sel;
        List<int> acts;
        (string Xuid, IReadOnlyList<MessageLine>? Lines, string? Problem) lines;
        lock (_gate) { p = _mPanel; open = _mThread; sel = _mSel; acts = MActions(); lines = _mLines; }
        var hits = new List<(SKRect, int)>();

        using (var dim = Fill(new SKColor(0, 0, 0, 0x8C))) c.DrawRect(0, 0, CanvasWidth, CanvasHeight, dim);
        float pw = 1560, ph = 960, px = (CanvasWidth - pw) / 2, py = (CanvasHeight - ph) / 2;
        var panel = new SKRect(px, py, px + pw, py + ph);
        using (var bg = Fill(Panel)) c.DrawRoundRect(panel, 32, 32, bg);
        using (var border = new SKPaint { Color = new SKColor(0x3D, 0xDC, 0x97, 0x50), IsStroke = true, StrokeWidth = 2, IsAntialias = true })
            c.DrawRoundRect(panel, 32, 32, border);
        float lx = px + 64, w = pw - 128, y = py + 76;
        int Sel(int act) => acts.IndexOf(act) == sel ? 1 : 0;
        var now = DateTimeOffset.UtcNow;

        if (open is null)
        {
            using (var label = Font(Bold, 20, Accent)) c.DrawText("MESSAGES", lx, y, label);
            using (var title = Font(Bold, 46, Text)) c.DrawText("Messages", lx, y + 58, title);
            using (var sub = Font(Regular, 24, Muted))
            {
                string line = p.Problem ?? (p.Loading ? "Checking your messages…"
                    : p.Threads.Count == 0 && p.Invites.Count == 0 ? "No messages yet. Messages from friends show up here."
                    : p.Unread == 0 ? "All read" : p.Unread == 1 ? "1 unread conversation" : $"{p.Unread} unread conversations");
                sub.Color = p.Problem is null ? Muted : Warn;
                c.DrawText(Trim(line, sub, w), lx, y + 104, sub);
            }
            y += 150;
            using var name = Font(Bold, 26, Text);
            using var meta = Font(Regular, 22, Muted);
            if (p.Invites.Count > 0)
            {
                using (var sec = Font(Bold, 17, Faint)) c.DrawText("INVITES", lx, y, sec);
                y += 16;
                for (int i = 0; i < Math.Min(p.Invites.Count, 2); i++)
                {
                    var inv = p.Invites[i];
                    var row = new SKRect(lx, y, lx + w, y + 70);
                    using (var tile = Fill(Tile)) c.DrawRoundRect(row, 18, 18, tile);
                    DrawAvatar(c, row.Left + 40, row.MidY, 22, inv.Name, Warn);
                    float right = row.Right - 12;
                    foreach (var (label, act, danger) in new[] { ("Dismiss", ActDismiss + i, true), ("Accept on the console", ActAccept + i, false) })
                    {
                        using var bf = Font(Bold, 24, Text);
                        float bw = bf.MeasureText(label) + 56;
                        var btn = new SKRect(right - bw, row.Top + 10, right, row.Bottom - 10);
                        DrawButton(c, btn, label, Sel(act) == 1, danger);
                        hits.Add((btn, act));
                        right -= bw + 12;
                    }
                    float tx = row.Left + 78;
                    string when = XboxSocial.Ago(now - inv.At);
                    c.DrawText(Trim(inv.Text, name, right - tx - meta.MeasureText(when) - 40), tx, row.MidY + 9, name);
                    c.DrawText(when, tx + Math.Min(name.MeasureText(inv.Text), right - tx - meta.MeasureText(when) - 40) + 18, row.MidY + 8, meta);
                    y += 82;
                }
                y += 14;
            }
            using (var sec = Font(Bold, 17, Faint)) c.DrawText("CONVERSATIONS", lx, y, sec);
            y += 16;
            // As many rows as fit above the buttons, scrolled so the selected one shows.
            const float rh = 84;
            int fit = Math.Max(1, (int)((py + ph - 190 - y) / (rh + 6)));
            int selThread = acts[Math.Clamp(sel, 0, acts.Count - 1)] is var sa && sa is >= ActThread and < ActQuick ? sa - ActThread : 0;
            int first = Math.Clamp(selThread - fit + 1, 0, Math.Max(0, p.Threads.Count - fit));
            for (int i = first; i < Math.Min(p.Threads.Count, first + fit); i++)
            {
                var t = p.Threads[i];
                var row = new SKRect(lx, y, lx + w, y + rh);
                bool on = Sel(ActThread + i) == 1;
                using (var tile = Fill(on ? Accent.WithAlpha(0x2E) : Tile)) c.DrawRoundRect(row, 18, 18, tile);
                if (on) using (var ring = new SKPaint { Color = Accent, IsStroke = true, StrokeWidth = 2.5f, IsAntialias = true }) c.DrawRoundRect(row, 18, 18, ring);
                DrawAvatar(c, row.Left + 44, row.MidY, 26, t.Name, t.Unread ? Accent : Muted);
                float tx = row.Left + 90;
                string when = XboxSocial.Ago(now - t.At);
                float whenW = meta.MeasureText(when);
                name.Color = on ? Accent : Text;
                c.DrawText(Trim(t.Name, name, w - 260), tx, row.Top + 36, name);
                if (t.Favourite)
                    using (var star = Font(Bold, 22, Warn)) DrawRich(c, "★", tx + name.MeasureText(Trim(t.Name, name, w - 260)) + 10, row.Top + 35, star);
                meta.Color = t.Unread ? Text : Muted;
                DrawRich(c, TrimRich(t.Preview, meta, w - 190 - whenW), tx, row.Top + 68, meta);
                meta.Color = Muted;
                c.DrawText(when, row.Right - 28 - whenW, row.Top + 36, meta);
                if (t.Unread) using (var dot = Fill(Accent)) c.DrawCircle(row.Right - 36, row.Top + 60, 7, dot);
                hits.Add((row, ActThread + i));
                y += rh + 6;
            }
        }
        else
        {
            var t = p.Threads.FirstOrDefault(x => x.Xuid == open);
            string who = t?.Name ?? "Conversation";
            using (var label = Font(Bold, 20, Accent)) c.DrawText("MESSAGES", lx, y, label);
            using (var title = Font(Bold, 46, Text)) c.DrawText(Trim(who, title, w), lx, y + 58, title);
            y += 96;
            // The newest messages that fit, oldest at the top, theirs on the left and yours on the right.
            var area = new SKRect(lx, y, lx + w, py + ph - 300);
            using (var tile = Fill(new SKColor(0x12, 0x15, 0x1A))) c.DrawRoundRect(area, 20, 20, tile);
            using var body = Font(Regular, 26, Text);
            using var meta = Font(Regular, 19, Muted);
            if (lines.Xuid != open || lines.Lines is null || lines.Lines.Count == 0)
            {
                string msg = lines.Xuid == open && lines.Problem is { } pr ? pr : lines.Xuid == open && lines.Lines is { Count: 0 } ? "No messages yet. Say hello." : "Loading messages…";
                using var f = Font(Bold, 26, lines.Problem is null ? Muted : Warn);
                c.DrawText(msg, area.MidX - f.MeasureText(msg) / 2, area.MidY + 9, f);
            }
            else
            {
                float maxBubble = w * 0.62f, by = area.Bottom - 20;
                foreach (var m in lines.Lines.Reverse())
                {
                    var wrapped = WrapRich(m.Text, body, maxBubble - 48, 3);
                    float bh = wrapped.Count * 36 + 30, bw = wrapped.Max(l => MeasureRich(l, body)) + 48;
                    bw = Math.Max(bw, meta.MeasureText(XboxSocial.Ago(now - m.At)) + 48);
                    float top = by - bh - 26;
                    if (top < area.Top + 16) break;
                    float bx = m.FromMe ? area.Right - 24 - bw : area.Left + 24;
                    var bubble = new SKRect(bx, top, bx + bw, top + bh);
                    using (var bf = Fill(m.FromMe ? Mine : Tile)) c.DrawRoundRect(bubble, 20, 20, bf);
                    float ly = top + 40;
                    foreach (var l in wrapped) { DrawRich(c, l, bx + 24, ly, body); ly += 36; }
                    string when = (m.FromMe ? "You · " : "") + XboxSocial.Ago(now - m.At);
                    c.DrawText(when, m.FromMe ? bubble.Right - meta.MeasureText(when) - 6 : bubble.Left + 6, bubble.Bottom + 22, meta);
                    by = top - 10;
                }
            }
            // Quick replies, then Type a reply.
            float qy = area.Bottom + 28, qx = lx;
            using (var sec = Font(Bold, 17, Faint)) c.DrawText("REPLY", lx, qy + 4, sec);
            qy += 20;
            using var qf = Font(Bold, 25, Text);
            for (int i = 0; i <= QuickReplies.Length; i++)
            {
                int act = i < QuickReplies.Length ? ActQuick + i : MActType;
                string label = i < QuickReplies.Length ? QuickReplies[i] : "Type a reply…";
                float bw = MeasureRich(label, qf) + 60;
                var r = new SKRect(qx, qy, qx + bw, qy + 64);
                DrawRichButton(c, r, label, Sel(act) == 1);
                hits.Add((r, act));
                qx += bw + 14;
            }
        }

        // Back, and how to use it.
        float bby = py + ph - 150, bbh = 64;
        using (var bf0 = Font(Bold, 26, Text))
        {
            var r = new SKRect(lx, bby, lx + bf0.MeasureText("Back") + 64, bby + bbh);
            DrawButton(c, r, "Back", Sel(MActBack) == 1, danger: false);
            hits.Add((r, MActBack));
        }
        using (var hint = Font(Regular, 20, Faint))
        {
            string h = open is null
                ? "D-pad or arrows  move   ·   A or Enter  open   ·   B  back to the menu"
                : "D-pad or arrows  move   ·   A or Enter  send   ·   B  back to your messages";
            c.DrawText(h, lx, bby + bbh + 48, hint);
        }
        lock (_gate) { _mHits.Clear(); _mHits.AddRange(hits); _mPanelRect = panel; }
    }

    /// <summary>Top right, over the game for a few seconds: who wrote and what they said.</summary>
    private void DrawMessageToast(SKCanvas c)
    {
        (string Name, string Text)? t;
        lock (_gate)
        {
            if (_mToastUntilMs > 0 && Now >= _mToastUntilMs) { _mToastUntilMs = 0; _mToast = null; }
            t = _mToast;
        }
        if (t is not { } m) return;
        using var nf = Font(Bold, 25, Text);
        using var tf = Font(Regular, 23, Text.WithAlpha(0xDD));
        using var hf = Font(Regular, 17, Muted);
        const string hint = "Stream menu › Messages to reply";
        float w = Math.Clamp(Math.Max(nf.MeasureText(m.Name), MeasureRich(m.Text, tf)) + 130, 420, 660), h = 116;
        float x = CanvasWidth - w - 40, y = 40;
        var r = new SKRect(x, y, x + w, y + h);
        using (var bg = Fill(new SKColor(0x16, 0x1A, 0x20, 0xF0))) c.DrawRoundRect(r, 24, 24, bg);
        using (var edge = new SKPaint { Color = Accent.WithAlpha(0x70), IsStroke = true, StrokeWidth = 2, IsAntialias = true }) c.DrawRoundRect(r, 24, 24, edge);
        DrawAvatar(c, x + 50, y + h / 2, 28, m.Name, Accent);
        float tx = x + 96, max = w - 96 - 26;
        c.DrawText(Trim(m.Name, nf, max), tx, y + 40, nf);
        DrawRich(c, TrimRich(m.Text, tf, max), tx, y + 74, tf);
        c.DrawText(Trim(hint, hf, max), tx, y + 100, hf);
    }

    /// <summary>A round badge with the friend's first letter (no pictures in the stream: they'd need downloading).</summary>
    private static void DrawAvatar(SKCanvas c, float cx, float cy, float r, string name, SKColor tone)
    {
        using (var bg = Fill(tone.WithAlpha(0x33))) c.DrawCircle(cx, cy, r, bg);
        using (var ring = new SKPaint { Color = tone.WithAlpha(0x90), IsStroke = true, StrokeWidth = 2, IsAntialias = true }) c.DrawCircle(cx, cy, r, ring);
        string initial = name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?";
        using var f = Font(Bold, r * 0.95f, tone);
        c.DrawText(initial, cx - f.MeasureText(initial) / 2, cy + r * 0.34f, f);
    }

    private static void DrawRichButton(SKCanvas c, SKRect r, string label, bool selected)
    {
        using (var bg = Fill(selected ? Accent.WithAlpha(0x40) : new SKColor(0x26, 0x2B, 0x33))) c.DrawRoundRect(r, r.Height / 2, r.Height / 2, bg);
        if (selected)
            using (var ring = new SKPaint { Color = Accent, IsStroke = true, StrokeWidth = 2.5f, IsAntialias = true }) c.DrawRoundRect(r, r.Height / 2, r.Height / 2, ring);
        using var f = Font(Bold, 25, selected ? Accent : Text);
        DrawRich(c, label, r.MidX - MeasureRich(label, f) / 2, r.MidY + 9, f);
    }

    // ---- Text with emoji and other scripts: runs the menu's font lacks are drawn in one the system has ------------

    private static readonly Dictionary<int, SKTypeface?> Fallbacks = [];

    private static IEnumerable<(string Text, SKTypeface Face)> Runs(string text, SKTypeface face)
    {
        var sb = new System.Text.StringBuilder();
        SKTypeface? current = null;
        for (int i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
        {
            int cp = char.ConvertToUtf32(text, i);
            var use = cp < 0x80 || face.ContainsGlyph(cp) ? face : Fallback(cp) ?? face;
            if (current is not null && use != current) { yield return (sb.ToString(), current); sb.Clear(); }
            current = use;
            sb.Append(char.ConvertFromUtf32(cp));
        }
        if (sb.Length > 0) yield return (sb.ToString(), current!);
    }

    private static SKTypeface? Fallback(int cp)
    {
        lock (Fallbacks)
        {
            if (!Fallbacks.TryGetValue(cp, out var f)) Fallbacks[cp] = f = SKFontManager.Default.MatchCharacter(cp);
            return f;
        }
    }

    private static float MeasureRich(string text, SKPaint p)
    {
        var face = p.Typeface;
        float w = 0;
        foreach (var (run, f) in Runs(text, face)) { p.Typeface = f; w += p.MeasureText(run); }
        p.Typeface = face;
        return w;
    }

    private static void DrawRich(SKCanvas c, string text, float x, float y, SKPaint p)
    {
        var face = p.Typeface;
        foreach (var (run, f) in Runs(text, face)) { p.Typeface = f; c.DrawText(run, x, y, p); x += p.MeasureText(run); }
        p.Typeface = face;
    }

    private static string TrimRich(string text, SKPaint p, float max)
    {
        if (MeasureRich(text, p) <= max) return text;
        var info = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        var parts = new List<string>();
        while (info.MoveNext()) parts.Add((string)info.Current);
        while (parts.Count > 1 && MeasureRich(string.Concat(parts) + "…", p) > max) parts.RemoveAt(parts.Count - 1);
        return string.Concat(parts) + "…";
    }

    /// <summary>Breaks text into at most <paramref name="maxLines"/> lines that fit (the last one cut with "…").</summary>
    private static List<string> WrapRich(string text, SKPaint p, float max, int maxLines)
    {
        var lines = new List<string>();
        string line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string trial = line.Length == 0 ? word : line + " " + word;
            if (MeasureRich(trial, p) > max && line.Length > 0)
            {
                lines.Add(line);
                line = word;
                if (lines.Count == maxLines) break;
            }
            else line = trial;
        }
        if (lines.Count < maxLines && line.Length > 0) lines.Add(line);
        else if (lines.Count == maxLines && line.Length > 0) lines[^1] = TrimRich(lines[^1] + " " + line, p, max);
        for (int i = 0; i < lines.Count; i++) lines[i] = TrimRich(lines[i], p, max);
        if (lines.Count == 0) lines.Add("");
        return lines;
    }
}
