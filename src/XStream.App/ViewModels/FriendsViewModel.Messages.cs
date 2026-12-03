using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.Core.Xbox;
using XStream.Player;

namespace XStream.App.ViewModels;

/// <summary>A conversation on the Friends page's Messages tab.</summary>
public sealed class ConversationViewModel(MessageThread thread, IRelayCommand<ConversationViewModel> open)
{
    public MessageThread Thread { get; } = thread;
    public string Xuid => Thread.Xuid;
    public string Name => Thread.Name;
    public string Initial => Thread.Name.Length > 0 ? Thread.Name[..1].ToUpperInvariant() : "?";
    public string Preview => Thread.Preview;
    public string When => XboxSocial.Ago(DateTimeOffset.UtcNow - Thread.At);
    public bool Unread => Thread.Unread;
    public bool IsFavorite => Thread.Favourite;
    public IRelayCommand<ConversationViewModel> OpenCommand { get; } = open;
}

/// <summary>One message in the open conversation.</summary>
public sealed class ChatLineViewModel(string text, bool mine, DateTimeOffset at)
{
    public string Text { get; } = text;
    public bool Mine { get; } = mine;
    public bool Theirs => !Mine;
    public string When { get; } = (mine ? "You · " : "") + XboxSocial.Ago(DateTimeOffset.UtcNow - at);
}

/// <summary>
/// The Friends page's Messages tab: conversations (newest first), one conversation's recent messages, and replies
/// (quick replies or typed). The inbox is also looked at about once a minute in the background while no stream is
/// running (the stream looks for itself), for the unread count beside Friends in the sidebar.
/// </summary>
public sealed partial class FriendsViewModel
{
    private static readonly TimeSpan MessagesEvery = TimeSpan.FromSeconds(60);
    private MessageContacts? _contacts;
    private MessagePoller? _messagePoller;
    private CancellationTokenSource? _messageCts;
    private DateTime _messagesAt;
    private readonly HashSet<string> _dismissedInvites = [];
    /// <summary>Invites put away before a restart.</summary>
    private readonly XStream.Core.Config.SeenStore _invitesSeen = new(Path.Combine(XStream.Core.Config.AppPaths.Root, "invites-seen.json"));

    public bool IsMessagesTab => Tab == "Messages";
    public bool ShowConversations => IsMessagesTab && SelectedConversation is null;
    public bool ShowConversation => IsMessagesTab && SelectedConversation is not null;
    partial void OnTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsMessagesTab)); OnPropertyChanged(nameof(ShowConversations)); OnPropertyChanged(nameof(ShowConversation));
    }

    public ObservableCollection<ConversationViewModel> Conversations { get; } = [];
    public ObservableCollection<MessageInvite> Invites { get; } = [];
    [ObservableProperty] public partial bool IsLoadingMessages { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessagesError))] public partial string MessagesError { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoMessages))] public partial bool MessagesLoaded { get; set; }
    [ObservableProperty] public partial string MessagesSummary { get; set; } = "";
    public bool HasMessagesError => MessagesError.Length > 0;
    public bool NoMessages => MessagesLoaded && Conversations.Count == 0;
    public bool HasInvites => Invites.Count > 0;

    /// <summary>Unread conversations and new invites: the sidebar's badge.</summary>
    [ObservableProperty] public partial int UnreadMessages { get; set; }
    public event Action<int>? UnreadChanged;
    public bool HasUnreadMessages => UnreadMessages > 0;
    partial void OnUnreadMessagesChanged(int value) { OnPropertyChanged(nameof(HasUnreadMessages)); UnreadChanged?.Invoke(value); }

    // ---- One conversation ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowConversations), nameof(ShowConversation))]
    public partial ConversationViewModel? SelectedConversation { get; set; }
    public ObservableCollection<ChatLineViewModel> ChatLines { get; } = [];
    [ObservableProperty] public partial bool IsLoadingChat { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChatError))] public partial string ChatError { get; set; } = "";
    public bool HasChatError => ChatError.Length > 0;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendReplyCommand))] public partial string ReplyText { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendReplyCommand))] public partial bool IsSending { get; set; }
    [ObservableProperty] public partial string ChatNote { get; set; } = "";
    public string[] QuickReplies => StreamOverlay.QuickReplies;
    public int MaxReplyLength => XboxMessaging.MaxLength;
    private int _chatVersion;

    private MessageContacts Contacts => _contacts ??= new MessageContacts(_xbox.Social, _xbox.Messaging, _settings.Current.Locale);

    /// <summary>Starts the background look at the inbox (once). <paramref name="paused"/>: a stream is running, or signed out.</summary>
    public void StartMessagePolling(Func<bool> paused)
    {
        if (_messagePoller is not null) return;
        _messagePoller = new MessagePoller();
        _messageCts = new CancellationTokenSource();
        var ct = _messageCts.Token;
        _ = Task.Run(() => _messagePoller.RunAsync(async c =>
        {
            if (paused()) return;
            var inbox = await _xbox.Messaging.GetInboxAsync(ct: c);
            await Contacts.ResolveAsync(inbox, c);
            Dispatcher.UIThread.Post(() => ShowInbox(inbox));
        }, null, ct, every: MessagesEvery, first: TimeSpan.FromSeconds(5)));
    }

    /// <summary>A stream ended: look now (the stream may have read or sent messages).</summary>
    public void PokeMessages() => _messagePoller?.Poke();

    private async Task LoadMessagesAsync(bool force)
    {
        if (SelectedConversation is { } open) { await LoadChatAsync(open); return; }
        if (IsLoadingMessages || !force && MessagesLoaded && DateTime.UtcNow - _messagesAt < FreshFor) return;
        IsLoadingMessages = true;
        MessagesError = "";
        try
        {
            var inbox = await _xbox.Messaging.GetInboxAsync();
            await Contacts.ResolveAsync(inbox);
            ShowInbox(inbox);
        }
        catch (Exception ex) { MessagesError = Problem(ex, "your messages"); }
        finally { IsLoadingMessages = false; }
    }

    private void ShowInbox(ChatInbox inbox)
    {
        _messagesAt = DateTime.UtcNow;
        var panel = StreamMessages.Build(inbox, Contacts, _xbox.Messaging.MyXuid ?? "", _dismissedInvites, DateTimeOffset.UtcNow);
        var open = OpenConversationCommand;
        Conversations.Clear();
        foreach (var t in panel.Threads) Conversations.Add(new ConversationViewModel(t, open));
        Invites.Clear();
        foreach (var i in panel.Invites.Where(i => _invitesSeen.Of(i.Id) != XStream.Core.Config.SeenStore.State.Gone)) Invites.Add(i);
        MessagesSummary = panel.Threads.Count == 0 ? "" : panel.Unread switch { 0 => "All read", 1 => "1 unread", var n => $"{n} unread" };
        MessagesLoaded = true;
        UnreadMessages = panel.Unread + Invites.Count;
        OnPropertyChanged(nameof(NoMessages)); OnPropertyChanged(nameof(HasInvites));
        InboxShown?.Invoke();
    }

    /// <summary>The inbox was looked at (Conversations and Invites are up to date).</summary>
    public event Action? InboxShown;

    [RelayCommand]
    private async Task OpenConversation(ConversationViewModel? c)
    {
        if (c is null) return;
        SelectedConversation = c;
        ChatLines.Clear();
        ReplyText = ""; ChatNote = "";
        await LoadChatAsync(c);
    }

    [RelayCommand]
    private void CloseConversation()
    {
        _chatVersion++;
        SelectedConversation = null;
        ChatLines.Clear();
        ChatError = ""; ChatNote = "";
    }

    [RelayCommand] private void DismissInvite(MessageInvite? invite)
    {
        if (invite is null) return;
        _dismissedInvites.Add(invite.Id);
        _invitesSeen.Set(XStream.Core.Config.SeenStore.State.Gone, invite.Id);
        Invites.Remove(invite);
        InboxShown?.Invoke();
        UnreadMessages = Math.Max(0, UnreadMessages - 1);
        OnPropertyChanged(nameof(HasInvites));
    }

    private async Task LoadChatAsync(ConversationViewModel c)
    {
        int v = ++_chatVersion;
        IsLoadingChat = true;
        ChatError = "";
        try
        {
            var list = await _xbox.Messaging.GetConversationAsync(c.Xuid, 30);
            if (v != _chatVersion) return;
            string me = _xbox.Messaging.MyXuid ?? "";
            ChatLines.Clear();
            foreach (var m in list)
                ChatLines.Add(new ChatLineViewModel(m.IsInvite ? "Game invite" + (m.InviteGame is { Length: > 0 } g ? ": " + g : "") : m.Text, m.SenderXuid == me, m.At));
        }
        catch (Exception ex) { if (v == _chatVersion) ChatError = Problem(ex, "this conversation"); }
        finally { if (v == _chatVersion) IsLoadingChat = false; }
    }

    private bool CanSend => !IsSending && ReplyText.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendReply() => SendAsync(ReplyText, clear: true);

    [RelayCommand] private Task QuickReply(string? text) => text is null ? Task.CompletedTask : SendAsync(text, clear: false);

    private async Task SendAsync(string text, bool clear)
    {
        if (SelectedConversation is not { } c || IsSending || text.Trim().Length == 0) return;
        IsSending = true;
        ChatNote = "";
        try
        {
            await _xbox.Messaging.SendAsync(c.Xuid, text);
            if (clear) ReplyText = "";
            ChatNote = "Sent";
            await LoadChatAsync(c);
        }
        catch (Exception ex) { ChatNote = "Not sent. " + StreamMessages.Problem(ex); }
        finally { IsSending = false; }
    }

    private void ForgetMessages()
    {
        CloseConversation();
        Conversations.Clear(); Invites.Clear();
        _dismissedInvites.Clear();
        _contacts = null;
        MessagesLoaded = false;
        UnreadMessages = 0;
    }
}
