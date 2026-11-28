using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Pc;

namespace XStream.App.ViewModels;

/// <summary>A gaming PC in PC setup: whether it answers, whether it's paired, what's running on it.</summary>
public sealed partial class PcHostViewModel(PcHost host) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name), nameof(Address), nameof(IsPaired), nameof(StatusText), nameof(CanPair))]
    public partial PcHost Host { get; set; } = host;
    public string Name => Host.Name.Length > 0 ? Host.Name : Host.Address;
    public string Address => Host.Address;
    public bool IsPaired => Host.Paired;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(CanPair), nameof(CanQuit))] public partial bool IsOnline { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))] public partial bool IsChecking { get; set; } = true;
    /// <summary>The app running on the PC (0: none), and its name when known.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(CanQuit))] public partial int RunningApp { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(QuitText))] public partial string RunningName { get; set; } = "";
    public bool CanPair => !IsPaired && IsOnline;
    public bool CanQuit => IsPaired && IsOnline && RunningApp != 0;
    public string QuitText => "Quit " + (RunningName.Length > 0 ? RunningName : "app");
    public string StatusText =>
        IsChecking && !IsOnline ? "Checking…" :
        !IsOnline ? "Not answering (off, asleep, or Sunshine isn't running)" :
        !IsPaired ? "Online · not paired yet" :
        RunningApp != 0 ? $"Online · playing {(RunningName.Length > 0 ? RunningName : "an app")}" : "Online · paired";
}

/// <summary>
/// PC setup (a section of the Devices page): gaming PCs running Sunshine or another GameStream host. Finds them on the
/// network, adds one by address, pairs with a PIN shown here (typed into Sunshine's web page), unpairs, removes, and
/// quits a running app. Their games appear on Home through <see cref="PcHomeSource"/>. Needs no Xbox sign-in.
/// </summary>
public sealed partial class PcSetupViewModel : ObservableObject
{
    private readonly PcService _pcs;
    private CancellationTokenSource? _pairing;
    private bool _demo;

    public PcSetupViewModel(PcService pcs) => _pcs = pcs;

    /// <summary>A PC was added, paired, unpaired or removed, or an app was quit (Home refreshes its PC games).</summary>
    public event Action? Changed;

    public ObservableCollection<PcHostViewModel> Hosts { get; } = [];
    public bool Loaded { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsEmpty))] public partial bool IsSearching { get; set; }
    public bool IsEmpty => Hosts.Count == 0 && !IsSearching;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string Error { get; set; } = "";
    public bool HasError => Error.Length > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNotice))] public partial string Notice { get; set; } = "";
    public bool HasNotice => Notice.Length > 0;

    // Add by address.
    [ObservableProperty] public partial bool IsAdding { get; set; }
    [ObservableProperty] public partial string NewAddress { get; set; } = "";

    // Pairing: the PIN to type on the PC.
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPairing))] public partial string Pin { get; set; } = "";
    [ObservableProperty] public partial string PairingName { get; set; } = "";
    [ObservableProperty] public partial string PairingStep { get; set; } = "";
    public bool IsPairing => Pin.Length > 0;

    /// <summary>The section came into view: look for PCs the first time.</summary>
    public void Opened()
    {
        if (!Loaded && !_demo) _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_demo || IsSearching) return;
        Loaded = true;
        IsSearching = true;
        Error = "";
        try
        {
            // Saved PCs first (shown straight away), then whoever answers on the network.
            foreach (var h in _pcs.Saved()) Upsert(h);
            var probes = Hosts.ToList().Select(ProbeAsync).ToList();
            List<DiscoveredPc> found = [];
            try { found = await _pcs.DiscoverAsync(); } catch { /* no multicast here: saved and added PCs still work */ }
            foreach (var d in found)
                if (Hosts.All(x => x.Address != d.Address))
                    probes.Add(ProbeAsync(Upsert(new PcHost { Id = "ip:" + d.Address, Address = d.Address, Name = d.Name, HttpPort = d.Port })));
            await Task.WhenAll(probes);
        }
        finally { IsSearching = false; OnPropertyChanged(nameof(IsEmpty)); }
    }

    private PcHostViewModel Upsert(PcHost h)
    {
        var vm = Hosts.FirstOrDefault(x => x.Host.Id == h.Id || x.Address == h.Address);
        if (vm is null) { Hosts.Add(vm = new PcHostViewModel(h)); OnPropertyChanged(nameof(IsEmpty)); }
        else vm.Host = h;
        return vm;
    }

    private async Task ProbeAsync(PcHostViewModel vm)
    {
        vm.IsChecking = true;
        var (h, info) = await _pcs.ProbeAsync(vm.Host);
        vm.IsChecking = false;
        // Found on the network and already known under its real id: one card, not two.
        if (Hosts.FirstOrDefault(x => x != vm && x.Host.Id == h.Id) is { } twin) Hosts.Remove(twin);
        vm.Host = h;
        vm.IsOnline = info is not null;
        vm.RunningApp = info?.CurrentGame ?? 0;
        vm.RunningName = vm.RunningApp == 0 ? "" : _pcs.CachedApps(h).FirstOrDefault(a => a.Id == vm.RunningApp)?.Title ?? "";
    }

    [RelayCommand] private void ShowAdd() { IsAdding = true; NewAddress = ""; }
    [RelayCommand] private void CancelAdd() => IsAdding = false;

    [RelayCommand]
    private async Task AddAsync()
    {
        var addr = NewAddress.Trim();
        if (addr.Length == 0) return;
        Error = "";
        int port = GameStreamPorts.Http;
        // "host:port" (not an IPv6 address): a PC on another HTTP port.
        if (addr.Count(c => c == ':') == 1 && int.TryParse(addr[(addr.IndexOf(':') + 1)..], out var p)) { port = p; addr = addr[..addr.IndexOf(':')]; }
        IsAdding = false;
        var vm = Upsert(new PcHost { Id = "ip:" + addr, Address = addr, HttpPort = port });
        await ProbeAsync(vm);
        if (!vm.IsOnline)
        {
            Error = $"Nothing answered at {addr}. Check the PC is on and Sunshine is running, then try again.";
            Hosts.Remove(vm);
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }
        Changed?.Invoke();
        if (!vm.IsPaired) await Pair(vm);
    }

    [RelayCommand]
    private async Task Pair(PcHostViewModel? vm)
    {
        if (vm is null || IsPairing) return;
        Error = "";
        Notice = "";
        _pairing = new CancellationTokenSource();
        Pin = PcPairing.NewPin();
        PairingName = vm.Name;
        PairingStep = "Waiting for you to type the PIN on the PC";
        try
        {
            vm.Host = await Task.Run(() => _pcs.PairAsync(vm.Host, Pin, _pairing.Token));
            Notice = $"Paired with {vm.Name}. Its games are on Home.";
            Pin = "";
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { Pin = ""; }
        catch (Exception e)
        {
            Pin = "";
            Error = e is TimeoutException ? $"{vm.Name} stopped waiting for the PIN. Try again." : $"Pairing with {vm.Name} didn't work: {e.Message}";
        }
    }

    [RelayCommand]
    private void CancelPair()
    {
        _pairing?.Cancel();
        Pin = "";
    }

    [RelayCommand]
    private async Task Unpair(PcHostViewModel? vm)
    {
        if (vm is null || !vm.IsPaired || _demo) return;
        vm.Host = await _pcs.UnpairAsync(vm.Host);
        Notice = $"Unpaired {vm.Name}";
        Changed?.Invoke();
    }

    [RelayCommand]
    private void Remove(PcHostViewModel? vm)
    {
        if (vm is null || _demo) return;
        _pcs.Forget(vm.Host);
        Hosts.Remove(vm);
        OnPropertyChanged(nameof(IsEmpty));
        Changed?.Invoke();
    }

    [RelayCommand]
    private async Task Quit(PcHostViewModel? vm)
    {
        if (vm is null || vm.RunningApp == 0 || _demo) return;
        try
        {
            await _pcs.QuitAsync(vm.Host);
            Notice = $"Quit {(vm.RunningName.Length > 0 ? vm.RunningName : "the app")} on {vm.Name}";
            vm.RunningApp = 0;
            Changed?.Invoke();
        }
        catch (Exception e) { Error = $"Couldn't quit the app on {vm.Name}: {(e is TimeoutException ? "it didn't answer" : e.Message)}"; }
    }

    /// <summary>The PCs in the list now (Home's PC games come from the paired ones).</summary>
    public IReadOnlyList<PcHostViewModel> Snapshot() => Hosts.ToList();

    /// <summary>
    /// XSTREAM_DEMO_PCS=1|pair|empty (testing and screenshots): sample PCs, no network; "pair" shows the PIN panel,
    /// "empty" the first-run state. Nothing is saved or started.
    /// </summary>
    public void Demo(string mode)
    {
        _demo = true;
        Loaded = true;
        Hosts.Clear();
        if (mode == "empty") { OnPropertyChanged(nameof(IsEmpty)); return; }
        Hosts.Add(new PcHostViewModel(new PcHost { Id = "demo-1", Name = "GAMING-PC", Address = "192.168.1.20", ServerCertPem = "demo" })
            { IsOnline = true, IsChecking = false, RunningApp = 3, RunningName = "Cyberpunk 2077" });
        Hosts.Add(new PcHostViewModel(new PcHost { Id = "demo-2", Name = "Den PC", Address = "192.168.1.31" }) { IsOnline = true, IsChecking = false });
        Hosts.Add(new PcHostViewModel(new PcHost { Id = "demo-3", Name = "Office", Address = "192.168.1.44", ServerCertPem = "demo" }) { IsChecking = false });
        if (mode == "pair") { Pin = "4927"; PairingName = "Den PC"; PairingStep = "Waiting for you to type the PIN on the PC"; }
        OnPropertyChanged(nameof(IsEmpty));
    }
}
