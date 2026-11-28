using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.Core.PlayStation;

namespace XStream.App.ViewModels;

/// <summary>One PlayStation on the page: found on the network, paired with Vexel, or both.</summary>
public sealed partial class PsConsoleRow : ObservableObject
{
    public required string HostId { get; init; }
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(KindText))] public partial PsConsoleKind Kind { get; set; }
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(IsOn), nameof(IsAsleep), nameof(CanWake), nameof(Detail))]
    public partial PsPower Power { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(IsOn), nameof(IsAsleep), nameof(CanWake), nameof(Detail))]
    public partial bool Seen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanWake), nameof(CanRegister), nameof(Detail))] public partial bool IsPaired { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Detail))] public partial string? Playing { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }

    public string KindText => Kind == PsConsoleKind.PS5 ? "PS5" : "PS4";
    public bool IsOn => Seen && Power == PsPower.On;
    public bool IsAsleep => Seen && Power == PsPower.Standby;
    public bool CanWake => IsPaired && IsAsleep;
    public bool CanRegister => !IsPaired;
    public string StatusText => !Seen ? "Not found" : Power switch { PsPower.On => "On", PsPower.Standby => "Rest mode", _ => "Unknown" };
    public string Detail =>
        (Address.Length > 0 ? Address : "address unknown") +
        (IsOn && Playing is { Length: > 0 } p ? " · " + p : "") +
        (IsPaired ? " · paired with Vexel" : " · not paired yet");
}

/// <summary>
/// PlayStation setup, a section of the Devices page: consoles on this network (PS4 and PS5), pairing with the PIN
/// from the console's Remote Play settings, wake from rest mode, and forget. Needs no Xbox sign-in. Everything is
/// saved to playstation.json. Streaming starts from Home (<see cref="PlayStationHomeSource"/>).
/// </summary>
public sealed partial class PlayStationSetupViewModel : ObservableObject
{
    private PsStore _store = PsStore.Load();

    /// <summary>Where PS5 owners report how the Preview went (it hasn't been tried on many consoles).</summary>
    public const string ReportUrl = "https://github.com/tjrchampion/xstream/issues/new?title=PlayStation%20preview%3A%20&labels=playstation";

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private static void Report() => Services.Platform.Open(ReportUrl);

    /// <summary>Something about the consoles changed (found, paired, woken, forgotten): Home rebuilds its tiles. UI thread.</summary>
    public event Action? Changed;
    /// <summary>The pairings as saved (Home reads names, keys and when each was last streamed).</summary>
    public PsStore Store => _store;
    public bool IsDemo => _demo;

    public PlayStationSetupViewModel()
    {
        AccountText = _store.AccountId ?? "";
        HelperMissing = !PsHelperLocator.Available;
        foreach (var c in _store.Consoles) Upsert(c.HostId, r => { r.Name = c.Name; r.Kind = c.Kind; r.Address = c.Address; r.IsPaired = true; });
        Consoles.CollectionChanged += (_, _) => Changed?.Invoke();
    }

    /// <summary>Read playstation.json again (the stream saves when it was last played).</summary>
    public void Reload()
    {
        if (_demo) return;
        _store = PsStore.Load();
        Changed?.Invoke();
    }

    public ObservableCollection<PsConsoleRow> Consoles { get; } = [];
    public bool HasConsoles => Consoles.Count > 0;
    public bool NoConsoles => Consoles.Count == 0 && !Searching;

    /// <summary>vexel-ps (the separate program that pairs and streams) isn't on this computer: finding consoles still works.</summary>
    [ObservableProperty] public partial bool HelperMissing { get; set; }
    public string HelperText => PsHelperLocator.MissingMessage;
    /// <summary>Where PlayStation streaming comes from (shown at the bottom of the section).</summary>
    public string LicenceText => PsHelperLocator.LicenceNote;

    // ---- Account --------------------------------------------------------------------------------------------
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAccountProblem))] public partial string AccountText { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAccountProblem))] public partial string AccountProblem { get; set; } = "";
    public bool HasAccountProblem => AccountProblem.Length > 0;
    [ObservableProperty] public partial string AccountSaved { get; set; } = "";
    public string AccountHelp => PsAccountId.Help + " It isn't shown in the console's menus: PSN account ID lookup tools read it from your profile.";
    partial void OnAccountTextChanged(string value) { AccountProblem = ""; AccountSaved = ""; }

    [RelayCommand]
    private void SaveAccount()
    {
        if (PsAccountId.Normalize(AccountText, out var problem) is not { } id) { AccountProblem = problem; return; }
        _store = _store with { AccountId = id };
        Save();
        AccountText = id;
        AccountSaved = "Saved";
    }

    // ---- Search ---------------------------------------------------------------------------------------------
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoConsoles))] public partial bool Searching { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string Error { get; set; } = "";
    public bool HasError => Error.Length > 0;
    /// <summary>An address to ask directly (a console on another subnet, or when broadcasts are blocked).</summary>
    [ObservableProperty] public partial string AddressText { get; set; } = "";
    public bool Loaded { get; private set; }

    public void Opened() { if (!Loaded && !_demo) _ = SearchAsync(); }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (Searching || _demo) return;
        Error = "";
        IPAddress? target = null;
        if (AddressText.Trim() is { Length: > 0 } a && !IPAddress.TryParse(a, out target)) { Error = "That isn't an IP address (like 192.168.1.20)."; return; }
        Searching = true;
        try
        {
            var found = await PsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(2.5), target);
            Loaded = true;
            foreach (var r in Consoles) r.Seen = false;
            foreach (var f in found)
            {
                Upsert(f.HostId, r => { r.Name = f.Name; r.Kind = f.Kind; r.Address = f.Address.ToString(); r.Power = f.Power; r.Seen = true; r.Playing = f.RunningTitle; });
                // A paired console that moved to a new address: remember where it is now.
                if (_store.Consoles.FirstOrDefault(c => c.HostId == f.HostId) is { } paired && paired.Address != f.Address.ToString())
                {
                    _store = _store.With(paired with { Address = f.Address.ToString() });
                    Save();
                }
            }
            if (found.Count == 0 && Consoles.Count == 0)
                Error = target is null ? "No PlayStation answered. Check it's on or in rest mode, on the same network, with Remote Play turned on." : $"Nothing answered at {target}.";
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or PsException) { Error = "Couldn't search: " + ex.Message; }
        finally { Searching = false; OnPropertyChanged(nameof(NoConsoles)); Changed?.Invoke(); }
    }

    private PsConsoleRow Upsert(string hostId, Action<PsConsoleRow> set)
    {
        var row = Consoles.FirstOrDefault(r => r.HostId.Equals(hostId, StringComparison.OrdinalIgnoreCase));
        if (row is null) { row = new PsConsoleRow { HostId = hostId }; Consoles.Add(row); }
        set(row);
        OnPropertyChanged(nameof(HasConsoles)); OnPropertyChanged(nameof(NoConsoles));
        return row;
    }

    // ---- Pair -----------------------------------------------------------------------------------------------
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPairing))] public partial PsConsoleRow? PairTarget { get; set; }
    public bool IsPairing => PairTarget is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPinProblem))] public partial string PinText { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPinProblem))] public partial string PinProblem { get; set; } = "";
    public bool HasPinProblem => PinProblem.Length > 0;
    [ObservableProperty] public partial bool PairBusy { get; set; }
    public string PairSteps => PairTarget?.Kind == PsConsoleKind.PS4
        ? "On the PS4: Settings › Remote Play Connection Settings › Add Device. It shows an 8-digit number for about five minutes."
        : "On the PS5: Settings › System › Remote Play › Link Device. It shows an 8-digit number for about five minutes.";
    partial void OnPairTargetChanged(PsConsoleRow? value) { OnPropertyChanged(nameof(PairSteps)); PinText = ""; PinProblem = ""; }
    partial void OnPinTextChanged(string value) => PinProblem = "";

    [RelayCommand] private void Register(PsConsoleRow row) => PairTarget = row;
    [RelayCommand] private void CancelPair() => PairTarget = null;

    [RelayCommand]
    private async Task PairAsync()
    {
        if (PairTarget is not { } row || PairBusy) return;
        if (PsAccountId.Normalize(AccountText, out var aproblem) is not { } account) { PinProblem = "First enter your PSN account ID above. " + aproblem; return; }
        if (PsRegistration.NormalizePin(PinText, out var problem) is not { } pin) { PinProblem = problem; return; }
        if (!IPAddress.TryParse(row.Address, out var address)) { PinProblem = "Search for the console first, so Vexel knows where it is."; return; }
        if (!PsHelperLocator.Available) { PinProblem = PsHelperLocator.MissingMessage; return; }
        PairBusy = true;
        try
        {
            var console = new PsFoundConsole(address, row.Kind, row.Power, row.HostId, row.Name, 0, "", "", null, null);
            var reg = await PsRegistration.RegisterAsync(console, account, pin);
            _store = _store with { AccountId = account };
            _store = _store.With(reg);
            Save();
            row.IsPaired = true;
            row.Name = reg.Name;
            PairTarget = null;
            Changed?.Invoke();
        }
        catch (PsException ex) { PinProblem = ex.Message; }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { PinProblem = "Couldn't reach the console: " + ex.Message; }
        finally { PairBusy = false; }
    }

    [RelayCommand]
    private void Forget(PsConsoleRow row)
    {
        _store = _store.Without(row.HostId);
        Save();
        row.IsPaired = false;
        if (!row.Seen) Consoles.Remove(row);
        OnPropertyChanged(nameof(HasConsoles)); OnPropertyChanged(nameof(NoConsoles));
        Changed?.Invoke();
    }

    // ---- Wake ---------------------------------------------------------------------------------------
    [RelayCommand]
    private async Task WakeAsync(PsConsoleRow row)
    {
        if (_store.Find(row.HostId) is not { } reg || !IPAddress.TryParse(row.Address, out var address)) return;
        row.Busy = true;
        Error = "";
        try
        {
            await PsRemote.WakeAsync(address, reg);
            if (await PsDiscovery.WaitUntilOnAsync(address, TimeSpan.FromSeconds(30)) is { } on) { row.Power = on.Power; row.Seen = true; }
            else Error = $"{row.Name} didn't wake up. Check \"Stay connected to the internet\" and \"Enable turning on from the network\" in its rest mode settings.";
        }
        catch (Exception ex) when (ex is PsException or System.Net.Sockets.SocketException) { Error = ex.Message; }
        finally { row.Busy = false; Changed?.Invoke(); }
    }

    private void Save()
    {
        try { _store.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error = "Couldn't save: " + ex.Message; }
    }

    // ---- Demo -----------------------------------------------------------------------------------------------
    private bool _demo;

    /// <summary>
    /// XSTREAM_DEMO_PS=1|register|nohelper (testing): sample consoles, no network, nothing saved; "register" also opens the
    /// pairing panel for the unpaired one, "nohelper" shows the helper-missing notice.
    /// </summary>
    public void Demo(string mode)
    {
        _demo = true;
        Loaded = true;
        Consoles.Clear();
        // Nothing from this computer in a screenshot: made-up pairings for the two paired samples.
        _store = new PsStore
        {
            Consoles =
            [
                new() { HostId = "D1", Name = "Living room PS5", Kind = PsConsoleKind.PS5, Address = "192.168.1.40", RegistKey = "", RpKey = "", LastStreamed = DateTime.UtcNow.AddHours(-3) },
                new() { HostId = "D2", Name = "Bedroom PS4", Kind = PsConsoleKind.PS4, Address = "192.168.1.52", RegistKey = "", RpKey = "", LastStreamed = DateTime.UtcNow.AddDays(-4) },
            ],
        };
        AccountText = "AQIDBAUGBwg=";
        Upsert("D1", r => { r.Name = "Living room PS5"; r.Kind = PsConsoleKind.PS5; r.Address = "192.168.1.40"; r.Power = PsPower.On; r.Seen = true; r.IsPaired = true; r.Playing = "Astro Bot"; });
        Upsert("D2", r => { r.Name = "Bedroom PS4"; r.Kind = PsConsoleKind.PS4; r.Address = "192.168.1.52"; r.Power = PsPower.Standby; r.Seen = true; r.IsPaired = true; });
        var den = Upsert("D3", r => { r.Name = "Den PS5"; r.Kind = PsConsoleKind.PS5; r.Address = "192.168.1.61"; r.Power = PsPower.On; r.Seen = true; });
        HelperMissing = mode == "nohelper";
        if (mode == "register") { PairTarget = den; PinText = "1234 56"; PinProblem = "The PIN is the 8 digits the console shows under Remote Play."; }
        Changed?.Invoke();
    }
}
