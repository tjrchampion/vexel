using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Accounts;
using XStream.Core.Pc;

namespace XStream.App.ViewModels;

/// <summary>
/// One account on the Accounts page, the first-run step and the "Connect your Xbox account" cards: its state in
/// words, and Connect / Reconnect / Disconnect. Follows the provider's Changed (on the UI thread).
/// </summary>
public sealed partial class AccountItemViewModel : ObservableObject
{
    private readonly Func<IAccountProvider, Task> _connect;

    public AccountItemViewModel(IAccountProvider provider, Func<IAccountProvider, Task> connect)
    {
        _connect = connect;
        Provider = provider;
    }

    /// <summary>The account behind it (a demo swaps in a pretend one, see <see cref="AccountsViewModel.Demo"/>).</summary>
    public IAccountProvider Provider
    {
        get;
        set
        {
            if (field is not null) field.Changed -= OnChanged;
            field = value;
            value.Changed += OnChanged;
            OnPropertyChanged(string.Empty);
        }
    } = null!;

    private void OnChanged() => Dispatcher.UIThread.Post(() => { OnPropertyChanged(string.Empty); Changed?.Invoke(); });

    /// <summary>State or name changed (UI thread).</summary>
    public event Action? Changed;

    public string Id => Provider.Id;
    public string Name => Provider.Name;
    public string Icon => Provider.Icon;
    public string Purpose => Provider.Purpose;
    public AccountState State => Provider.State;
    public string Status => Provider.Id == "discord"
        ? Provider.State == AccountState.Connected ? Provider.UserName is { Length: > 0 } u ? $"Discord is running · {u}" : "Discord is running" : "Discord isn't running"
        : AccountText.Status(Provider);
    /// <summary>What went wrong with something fetched after signing in ("No stream key yet…").</summary>
    public string? Problem => (Provider as OAuthAccount)?.Problem;
    public bool HasProblem => !string.IsNullOrEmpty(Problem);

    public bool IsConnected => State == AccountState.Connected;
    public bool IsExpired => State == AccountState.Expired;
    public bool IsNotSetUp => State == AccountState.NotSetUp;
    public bool IsConnecting => State == AccountState.Connecting;
    /// <summary>The status dot: on (connected), warn (expired), off.</summary>
    public bool DotOn => IsConnected;
    public bool DotWarn => IsExpired || IsConnecting;
    public bool ShowConnect => Provider.CanConnect && State is AccountState.NotConnected or AccountState.Expired;
    public string ConnectText => IsExpired ? "Reconnect" : "Connect";
    public bool ShowDisconnect => Provider.CanConnect && State is AccountState.Connected or AccountState.Expired;
    /// <summary>Discord: status only (nothing to connect).</summary>
    public bool IsStatusOnly => !Provider.CanConnect && !IsNotSetUp;

    /// <summary>The icon tile's colour.</summary>
    public IBrush Tint => new SolidColorBrush(Provider.Id switch
    {
        "xbox" => Color.Parse("#3DDC97"),
        "twitch" => Color.Parse("#B18CFF"),
        "youtube" => Color.Parse("#FF6B6B"),
        "discord" => Color.Parse("#8EA1FF"),
        _ => Color.Parse("#8E98A5"),
    });

    // ---- "Connect your Xbox account" cards (Home, Devices, Cloud, Friends) ---------------------------------------

    /// <summary>The card shows while the account isn't connected (or has expired).</summary>
    public bool ShowCard => State is AccountState.NotConnected or AccountState.Expired or AccountState.Connecting;
    public string CardTitle => IsExpired ? "Xbox sign-in expired" : "Connect your Xbox account";
    public string CardText => IsExpired
        ? (Provider.UserName is { Length: > 0 } n ? $"Microsoft no longer accepts the sign-in for {n}. " : "Microsoft no longer accepts the saved sign-in. ")
          + "Reconnect to see your consoles, cloud games and friends again. Your PCs and PlayStations keep working."
        : "Stream your Xbox consoles and Xbox Cloud Gaming, and see friends, messages and achievements. Sign in on your phone with a QR code. PCs and PlayStations don't need it.";

    [RelayCommand] private Task Connect() => _connect(Provider);

    [RelayCommand]
    private void Disconnect()
    {
        Provider.Disconnect();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Tell bindings to look again (after a refresh that doesn't raise Changed).</summary>
    public void Notify() => OnPropertyChanged(string.Empty);
}

/// <summary>PCs or PlayStations on the Accounts page: paired per device with a PIN, so a shortcut to Devices.</summary>
public sealed partial class DeviceShortcutViewModel(string name, string icon, string purpose, Action open) : ObservableObject
{
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public string Purpose { get; } = purpose;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status), nameof(HasAny))] public partial int Paired { get; set; }
    public bool HasAny => Paired > 0;
    public string Status => Paired switch { 0 => "None paired yet", 1 => "1 paired", var n => $"{n} paired" };
    [RelayCommand] private void Open() => open();
}

/// <summary>
/// Accounts: every service Vexel can sign in to, with its state and Connect / Reconnect / Disconnect, plus shortcuts
/// to Devices for PCs and PlayStations (paired per device, not an account). Also the first-run "Connect your stuff"
/// step (<see cref="IsFirstRun"/>), which shows the same, can be skipped, and never comes back once done.
/// </summary>
public sealed partial class AccountsViewModel : ObservableObject
{
    private readonly AccountsService _accounts;
    private readonly SettingsStore _settings;
    private readonly Func<int> _playStations;

    public AccountsViewModel(AccountsService accounts, SettingsStore settings, Func<IAccountProvider, Task> connect,
        Action<string> openDevices, Func<int> playStations)
    {
        _accounts = accounts;
        _settings = settings;
        _playStations = playStations;
        foreach (var a in accounts.All) Items.Add(new AccountItemViewModel(a, connect));
        Xbox = Items[0];
        foreach (var i in Items) i.Changed += () => OnPropertyChanged(nameof(Summary));
        Pcs = new DeviceShortcutViewModel("Gaming PCs", "Icon.Pc", "Stream a PC running Sunshine. Paired once per PC with a PIN, no account needed.",
            () => openDevices("pc"));
        PlayStations = new DeviceShortcutViewModel("PlayStations", "Icon.PlayStation",
            "Stream a PS5 or PS4. Paired once per console with a PIN and your PSN account ID, no sign-in here.", () => openDevices("ps"));
        Devices = [Pcs, PlayStations];
    }

    public ObservableCollection<AccountItemViewModel> Items { get; } = [];
    /// <summary>The Microsoft account: the cards on Home, Devices, Cloud and Friends bind to it.</summary>
    public AccountItemViewModel Xbox { get; }
    public DeviceShortcutViewModel Pcs { get; }
    public DeviceShortcutViewModel PlayStations { get; }
    public IReadOnlyList<DeviceShortcutViewModel> Devices { get; }
    /// <summary>Accounts that can be connected in the first-run step (not Discord).</summary>
    public IEnumerable<AccountItemViewModel> Connectable => Items.Where(i => i.Provider.CanConnect || i.IsNotSetUp);

    public string StoreText => $"Sign-ins and stream keys are kept in {AccountsService.StoreName}, never in settings.json or a diagnostics export.";

    /// <summary>The sidebar's account card: "Xbox · Major Tom", "Xbox sign-in expired", "No accounts connected".</summary>
    public string Summary
    {
        get
        {
            int n = Items.Count(i => i.IsConnected && i.Provider.CanConnect);
            if (Xbox.IsExpired) return "Xbox: reconnect";
            if (Xbox.IsConnected) return Xbox.Provider.UserName is { Length: > 0 } tag ? tag : "Xbox account";
            return n > 0 ? $"{n} connected" : "Not connected";
        }
    }

    /// <summary>The first-run step is showing.</summary>
    [ObservableProperty] public partial bool IsFirstRun { get; set; }

    /// <summary>At start-up: the first-run step if it hasn't been seen and nothing's connected yet (someone updating from
    /// an older Vexel who's signed in never sees it).</summary>
    public void MaybeShowFirstRun()
    {
        if (_settings.Current.AccountsIntroDone) return;
        bool any = Items.Any(i => i.IsConnected && i.Provider.CanConnect) || Xbox.IsExpired || Pcs.HasAny || PlayStations.HasAny;
        if (any) { _settings.Update(s => s with { AccountsIntroDone = true }); return; }
        IsFirstRun = true;
    }

    [RelayCommand]
    private void FinishFirstRun()
    {
        IsFirstRun = false;
        _settings.Update(s => s with { AccountsIntroDone = true });
    }

    /// <summary>The page was opened (or the first-run step shown): look at every account again.</summary>
    public async void Opened()
    {
        CountDevices();
        await _accounts.RefreshAllAsync();
        foreach (var i in Items) i.Notify();
        OnPropertyChanged(nameof(Summary));
    }

    private bool _demo;

    public void CountDevices()
    {
        if (_demo) return;
        try { Pcs.Paired = new PcHostStore().Load().Count(h => h.Paired); } catch { }
        try { PlayStations.Paired = _playStations(); } catch { }
    }

    public void Notify() { foreach (var i in Items) i.Notify(); OnPropertyChanged(nameof(Summary)); }

    // ---- Demo ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// XSTREAM_DEMO_ACCOUNTS=1|expired|firstrun|signedout (testing): sample states with no network. 1: Xbox and Twitch
    /// connected, YouTube not set up, Discord running. expired: the Xbox sign-in has expired. signedout: nothing connected.
    /// </summary>
    public void Demo(string mode)
    {
        _demo = true;
        bool expired = mode == "expired", signedOut = mode is "signedout" or "firstrun" or "signin";
        Items[0].Provider = new DemoAccount(_accounts.Xbox, signedOut ? AccountState.NotConnected : expired ? AccountState.Expired : AccountState.Connected, "Major Tom");
        Items[1].Provider = new DemoAccount(_accounts.Twitch, signedOut ? AccountState.NotConnected : AccountState.Connected, "AlexPlays");
        Items[2].Provider = new DemoAccount(_accounts.YouTube, signedOut ? AccountState.NotConnected : AccountState.NotSetUp, null);
        Items[3].Provider = new DemoAccount(_accounts.Discord, signedOut ? AccountState.NotConnected : AccountState.Connected, signedOut ? null : "alex");
        Pcs.Paired = signedOut ? 0 : 2;
        PlayStations.Paired = signedOut ? 0 : 1;
        IsFirstRun = mode == "firstrun";
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>A pretend account for screenshots: a fixed state, no network. Connect pretends to wait for the phone.</summary>
    public sealed class DemoAccount(IAccountProvider real, AccountState state, string? user) : IAccountProvider
    {
        public string Id => real.Id;
        public string Name => real.Name;
        public string Icon => real.Icon;
        public string Purpose => real.Purpose;
        public AccountState State { get; private set; } = state;
        public string? UserName => user;
        public bool CanConnect => real.Id != "discord"; // as if this build had its client ids
        public event Action? Changed;

        public async Task ConnectAsync(Action<DeviceAuthorization> showCode, CancellationToken ct = default)
        {
            string code = Id == "xbox" ? "K7QM-2XPA" : "WXYZ-QRST";
            string uri = Id switch { "xbox" => "https://www.microsoft.com/link", "twitch" => "https://www.twitch.tv/activate", _ => "https://www.google.com/device" };
            showCode(new DeviceAuthorization(code, uri, Id == "xbox" ? uri + "?otc=" + code : null, "demo", 5, DateTimeOffset.UtcNow.AddMinutes(14).AddSeconds(32)));
            await Task.Delay(Timeout.Infinite, ct);
        }

        public void Disconnect() { State = AccountState.NotConnected; Changed?.Invoke(); }
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
