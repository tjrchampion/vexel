using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.Core.Network;

namespace XStream.App.ViewModels;

/// <summary>A network in the list, and what it says of itself.</summary>
public sealed class WifiRow(WifiNetwork n)
{
    public WifiNetwork Network { get; } = n;
    public string Name => Network.Name;
    public string State => Network.Connected ? "Connected" : !Network.Joinable ? "Can't be joined" : Network.Saved ? "Saved" : Network.Secured ? "Password needed" : "Open: no password";
    public bool Connected => Network.Connected;
    public bool Locked => Network.Secured;
    public bool ShowBars => Network.Signal >= 0;
    public double Bar1 => On(1); public double Bar2 => On(2); public double Bar3 => On(3); public double Bar4 => On(4);
    private double On(int bar) => WifiStatus.Bars4(Network.Signal) >= bar ? 1 : 0.22;
}

/// <summary>A key of the menu's own keyboard, for where the system's doesn't come up.</summary>
public sealed record WifiKey(string Label, string Press);

/// <summary>Wi-Fi in quick settings: the signal by the battery, the networks, joining one and leaving it.</summary>
public sealed partial class WifiViewModel : ObservableObject
{
    private bool _shown, _syncing;
    private int _turn;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Has), nameof(Wired), nameof(Tile), nameof(Summary), nameof(ShowBars), nameof(ShowWired), nameof(IsOff), nameof(CanLeave),
        nameof(Bar1), nameof(Bar2), nameof(Bar3), nameof(Bar4), nameof(Spoken))]
    public partial WifiStatus Status { get; set; } = WifiStatus.None;
    public bool Has => Status.HasWifi;
    public bool Wired => Status.Wired;
    /// <summary>The bars by the battery (faint: not connected); a cable instead where that's the connection.</summary>
    public bool ShowBars => Has && (Status.Connected || !Wired);
    public bool ShowWired => Wired && !ShowBars;
    public bool IsOff => Has && !Status.On;
    public string Tile => !Has ? Wired ? "Cable" : "Not found" : !Status.On ? "Off" : Status.Name ?? (Wired ? "Cable" : "Not connected");
    public string Summary => !Has ? "This computer has no Wi-Fi that Vexel can reach." : !Status.On ? "Wi-Fi is off."
        : (Status.Name is { } n ? $"Connected to {n}" + (Status.Signal >= 0 ? $", signal {Status.Signal}%" : "") : "Not connected") + (Wired ? ". A cable is connected too." : ".");
    public string Spoken => ShowWired ? "Network: cable" : "Wi-Fi: " + Tile + (Status is { Connected: true, Signal: >= 0 } ? $", signal {Status.Signal}%" : "");
    public double Bar1 => On(1); public double Bar2 => On(2); public double Bar3 => On(3); public double Bar4 => On(4);
    private double On(int bar) => Status.Bars >= bar ? 1 : 0.22;
    public bool CanLeave => Status.Connected && Wifi.CanLeave;

    [ObservableProperty] public partial bool Radio { get; set; }
    partial void OnRadioChanged(bool value) { if (!_syncing) _ = Do(value ? "Turning Wi-Fi on…" : "Turning Wi-Fi off…", () => Wifi.TurnOn(value), then: value ? 2500 : 600); }

    public ObservableCollection<WifiRow> Networks { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Idle))] public partial bool Busy { get; set; }
    public bool Idle => !Busy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasMessage))] public partial string Message { get; set; } = "";
    public bool HasMessage => Message.Length > 0;
    /// <summary>The network being looked at (its choices, or its password).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Listing), nameof(Choosing), nameof(Typing), nameof(ChosenName), nameof(ChosenConnected), nameof(ChosenSaved))]
    public partial WifiRow? Chosen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Listing), nameof(Choosing), nameof(Typing))] public partial bool Asking { get; set; }
    public bool Listing => Chosen is null;
    public bool Choosing => Chosen is not null && !Asking;
    public bool Typing => Chosen is not null && Asking;
    public string ChosenName => Chosen?.Name ?? "";
    public bool ChosenConnected => Chosen?.Connected == true && Wifi.CanLeave;
    public bool ChosenSaved => Chosen?.Network.Saved == true && Wifi.CanLeave;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Shown))] public partial string Password { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Shown), nameof(MaskChar), nameof(RevealText))] public partial bool Reveal { get; set; }
    public char MaskChar => Reveal ? '\0' : '•';
    public string Shown => Reveal ? Password : new string('•', Password.Length);
    public string RevealText => Reveal ? "Hide" : "Show";

    private static readonly string[] Letters = ["1234567890", "qwertyuiop", "asdfghjkl-", "zxcvbnm_.@"];
    private static readonly string[] Symbols = ["!\"#$%^&*()", "+=/\\|<>[]{", "}:;'`~?,€£", "¡¿§°«»-_.@"];
    private bool _shift, _symbols;
    public ObservableCollection<WifiKey> Keys { get; } = [];
    private void LayKeys()
    {
        Keys.Clear();
        foreach (var row in _symbols ? Symbols : Letters)
            foreach (char c in row) { string k = (_shift && !_symbols ? char.ToUpperInvariant(c) : c).ToString(); Keys.Add(new(k, k)); }
    }
    [RelayCommand] private void Key(string? k) { if (Password.Length < 64) Password += k; }
    [RelayCommand] private void Space() => Key(" ");
    [RelayCommand] private void Rub() { if (Password.Length > 0) Password = Password[..^1]; }
    [RelayCommand] private void Shift() { _shift = !_shift; _symbols = false; LayKeys(); }
    [RelayCommand] private void Sym() { _symbols = !_symbols; LayKeys(); }
    [RelayCommand] private void ToggleReveal() => Reveal = !Reveal;

    /// <summary>The signal by the battery: asked again now and then while the menu's open.</summary>
    public async Task Refresh()
    {
        int turn = _turn;
        var s = await Task.Run(Wifi.Status);
        if (turn == _turn) Set(s);
    }
    private void Set(WifiStatus s)
    {
        Status = s;
        _syncing = true; Radio = s.On; _syncing = false;
    }

    /// <summary>The page came up or went.</summary>
    public void Show(bool on)
    {
        if (_shown == on) return;
        _shown = on;
        Chosen = null; Asking = false; Password = ""; Reveal = false; Message = "";
        if (on) _ = Scan();
    }

    /// <summary>B: out of the password or the choices first. False: nothing to go back from here.</summary>
    public bool Back()
    {
        if (Chosen is null) return false;
        Chosen = null; Asking = false; Password = "";
        return true;
    }
    [RelayCommand] private void GoBack() => Back();

    [RelayCommand]
    private async Task Scan()
    {
        if (Busy) return;
        Busy = true;
        Message = Networks.Count == 0 ? "Looking for networks…" : "";
        try
        {
            var (status, (list, error)) = await Task.Run(() => (Wifi.Status(), Wifi.Scan()));
            Set(status);
            Networks.Clear();
            foreach (var n in list) Networks.Add(new(n));
            if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_WIFI_KEYS") == "1" && Networks.Count > 0) Ask(Networks[^1]); // testing
            Message = error ?? (list.Count == 0 && status.On && status.HasWifi ? "No networks found." : "");
        }
        finally { Busy = false; }
    }

    private async Task<bool> Do(string saying, Func<string?> what, int then = 0)
    {
        if (Busy) { _syncing = true; Radio = Status.On; _syncing = false; return false; }
        Busy = true;
        _turn++;
        Message = saying;
        string? error = null;
        try
        {
            error = await Task.Run(what);
            if (error is null && then > 0) await Task.Delay(then);
            Set(await Task.Run(Wifi.Status));
        }
        finally { Busy = false; }
        if (error is not null) { Message = error; Services.StreamLauncher.Trace("Wi-Fi: " + error); return false; }
        Message = "";
        if (_shown) await Scan();
        return true;
    }

    /// <summary>A network pressed: a saved or open one is joined; a new one asks for its password; the one in use shows its choices.</summary>
    [RelayCommand]
    private async Task Choose(WifiRow? row)
    {
        if (row is null || Busy) return;
        var n = row.Network;
        if (n.Connected) { Chosen = row; Asking = false; return; }
        if (!n.Joinable) { Message = $"{n.Name} can't be joined from this device."; return; }
        if (n.Auth == "enterprise" && !n.Saved) { Message = Wifi.Check(n, null) ?? ""; return; }
        if (n.Secured && !n.Saved) { Ask(row); return; }
        string name = n.Name;
        if (await Do($"Joining {name}…", () => Wifi.Join(n, null))) Message = $"Connected to {name}.";
        else if (n is { Saved: true, Secured: true } && !OperatingSystem.IsMacOS()) { Chosen = row; Asking = false; } // another password, or forget it
    }

    /// <summary>The menu's own keys: only where the system's keyboard didn't come up.</summary>
    [ObservableProperty] public partial bool OwnKeys { get; set; }
    /// <summary>Set by the app: the menu takes the front (the system's keyboard types into whatever has it) and the password box the focus.</summary>
    public event Action? TypingStarted;
    private async Task BringKeyboard()
    {
        // A desktop with a keyboard of its own needs neither.
        if (GamepadsHere?.Invoke() == false && XStream.Core.Handheld.HandheldDevice.Current is null) { TypingStarted?.Invoke(); return; }
        TypingStarted?.Invoke();
        await Task.Delay(400);
        if (!Typing) return;
        bool up = await Task.Run(XStream.Core.Handheld.Shortcuts.ShowKeyboard);
        if (Typing) OwnKeys = !up;
    }
    /// <summary>Set by the app: is a controller connected?</summary>
    public Func<bool>? GamepadsHere { get; set; }
    [RelayCommand] private Task Keyboard() => BringKeyboard();

    private void Ask(WifiRow row) { Chosen = row; Asking = true; Password = ""; Reveal = false; _shift = _symbols = false; LayKeys(); Message = ""; OwnKeys = false; _ = BringKeyboard(); }
    [RelayCommand] private void NewPassword() { if (Chosen is { } c) Ask(c); }

    [RelayCommand]
    private async Task Join()
    {
        if (Chosen is not { } row || Busy) return;
        var n = row.Network;
        string pass = Password;
        if (Wifi.Check(n, pass) is { } no) { Message = no; return; }
        if (!await Do($"Joining {n.Name}…", () => Wifi.Join(n, pass))) return;
        Password = ""; Chosen = null; Asking = false;
        Message = $"Connected to {n.Name}.";
    }

    [RelayCommand]
    private async Task Leave() { if (await Do("Disconnecting…", Wifi.Leave, 800)) Back(); }

    [RelayCommand]
    private async Task Forget()
    {
        if (Chosen is not { } row) return;
        if (await Do($"Forgetting {row.Name}…", () => Wifi.Forget(row.Network), 800)) { Back(); Message = $"{row.Name} is forgotten."; }
    }
}
