using CommunityToolkit.Mvvm.ComponentModel;
using XStream.Core.Config;
using XStream.Core.Live;

namespace XStream.App.ViewModels;

/// <summary>
/// Settings › Go live: where to broadcast (Twitch, YouTube or your own RTMP server), the stream key (in the secret
/// store, never in settings.json), and the bitrate cap while live. With the site's account connected (Accounts) the
/// key is fetched from it and the paste box steps aside; otherwise you paste one, as before.
/// </summary>
public sealed partial class SettingsViewModel
{
    /// <summary>The accounts (set by the shell): Twitch and YouTube fetch the stream key.</summary>
    public AccountsViewModel? Accounts
    {
        get;
        set
        {
            field = value;
            if (value is not null) foreach (var i in value.Items) i.Changed += NotifyLiveAccount;
            NotifyLiveAccount();
        }
    }

    /// <summary>The selected site's account (Twitch or YouTube), if the shell knows it.</summary>
    private AccountItemViewModel? LiveAccount => Accounts?.Items.FirstOrDefault(i => i.Id == LiveSite switch
    {
        LiveService.Twitch => "twitch", LiveService.YouTube => "youtube", _ => "",
    });

    /// <summary>The site's account is connected and gave a key: "Stream key from your Twitch account".</summary>
    public bool LiveKeyFromAccount => LiveAccount is { IsConnected: true } && StreamKeyStore.Fetched(LiveSite).Length > 0;
    public bool ShowPasteKey => !LiveKeyFromAccount;
    /// <summary>The site has an account to connect (and it isn't): offer it under the paste box.</summary>
    public bool CanConnectLive => LiveAccount is { IsConnected: false, IsNotSetUp: false };
    public string LiveAccountText => LiveAccount is { } a
        ? $"Stream key from your {a.Name} account" + (a.Provider.UserName is { Length: > 0 } n ? $" ({n})" : "") : "";
    public string LiveConnectText => LiveAccount is { } a ? (a.IsExpired ? $"Reconnect {a.Name}" : $"Connect {a.Name} instead") : "";
    public string LiveConnectCaption => LiveAccount is { } a ? $"Sign in on your phone and Vexel fetches your {a.Name} stream key for you." : "";

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task ConnectLive()
    {
        if (LiveAccount is { } a) await a.ConnectCommand.ExecuteAsync(null);
        NotifyLiveAccount();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task FetchLiveKey()
    {
        if (LiveAccount is { } a) await a.Provider.RefreshAsync();
        NotifyLiveAccount();
    }

    private void NotifyLiveAccount()
    {
        foreach (var n in new[] { nameof(LiveKeyFromAccount), nameof(ShowPasteKey), nameof(CanConnectLive), nameof(LiveAccountText), nameof(LiveConnectText), nameof(LiveConnectCaption) })
            OnPropertyChanged(n);
    }

    public string[] LiveServiceNames { get; } = ["Twitch", "YouTube", "Custom RTMP server"];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LiveIsCustom), nameof(LiveCapText), nameof(LiveCapCaption), nameof(LiveKeyHint))]
    public partial int LiveServiceIndex { get; set; }
    partial void OnLiveServiceIndexChanged(int value)
    {
        NotifyLiveAccount();
        // A new site: its own limit (a custom server has none known, so 10 Mbps until you choose).
        Save(s => s with { LiveService = LiveSite, LiveMaxMbps = LiveSite == LiveService.Custom ? 10 : 0 });
        if (!_loading) { _loading = true; LiveMaxMbpsValue = DefaultCap; _loading = false; }
    }

    public bool LiveIsCustom => LiveServiceIndex == (int)LiveService.Custom;
    private LiveService LiveSite => (LiveService)Math.Clamp(LiveServiceIndex, 0, 2);
    private double DefaultCap => LiveServices.LimitMbps(LiveSite) is > 0 and var l ? l : 10;

    [ObservableProperty] public partial string LiveUrl { get; set; } = "";
    partial void OnLiveUrlChanged(string value) => Save(s => s with { LiveUrl = value.Trim() });

    /// <summary>The pasted stream key: saved to the secret store as it's typed, shown as dots.</summary>
    [ObservableProperty] public partial string LiveKey { get; set; } = "";
    partial void OnLiveKeyChanged(string value)
    {
        if (_loading) return;
        try { StreamKeyStore.Save(value); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    public string LiveKeyHint => LiveSite switch
    {
        LiveService.Twitch => "From your Twitch Creator Dashboard: Settings › Stream › Primary stream key.",
        LiveService.YouTube => "From YouTube Studio: Go live › Stream › Stream key.",
        _ => "The key (or stream name) your server expects after the address.",
    };

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LiveCapCaption))] public partial bool LiveCapBitrate { get; set; }
    partial void OnLiveCapBitrateChanged(bool value) => Save(s => s with { LiveCapBitrate = value });

    [ObservableProperty, NotifyPropertyChangedFor(nameof(LiveCapText), nameof(LiveCapCaption))] public partial double LiveMaxMbpsValue { get; set; }
    partial void OnLiveMaxMbpsValueChanged(double value) => Save(s => s with { LiveMaxMbps = Math.Round(value) });
    public string LiveCapText => $"{LiveMaxMbpsValue:0} Mbps";

    /// <summary>Why the cap exists, with this site's limit and the stream's own maximum.</summary>
    public string LiveCapCaption
    {
        get
        {
            string site = LiveServices.Name(LiveSite);
            double limit = LiveServices.LimitMbps(LiveSite);
            string why = "Vexel sends the console's own video as it is, without re-encoding it (no extra lag or work for this device), "
                         + "so the only way to fit a site's limit is to ask the console for less while you're live.";
            string facts = limit > 0 ? $" {site} takes up to {limit:0} Mbps; your stream can use up to {MaxMbps:0} Mbps." : $" Your stream can use up to {MaxMbps:0} Mbps.";
            return why + facts + (LiveCapBitrate ? $" While live it's capped at {LiveMaxMbpsValue:0} Mbps." : " Off: the stream may be refused or stutter for viewers.");
        }
    }

    private void LoadLive(AppSettings s)
    {
        LiveServiceIndex = (int)s.LiveService;
        LiveUrl = s.LiveUrl;
        LiveCapBitrate = s.LiveCapBitrate;
        LiveMaxMbpsValue = s.LiveMaxMbps > 0 ? s.LiveMaxMbps : DefaultCap;
        LiveKey = StreamKeyStore.Load();
    }
}
