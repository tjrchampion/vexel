using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XStream.App.Services;
using XStream.Core.Accounts;
using XStream.Player;

namespace XStream.App.ViewModels;

public enum PhoneSignInState { Requesting, Waiting, Done, Failed }

/// <summary>
/// "Sign in with your phone": the dialog every sign-in uses. It asks the account for a device code, shows a QR code
/// of the sign-in page (the code filled in where the service allows it) and the short code to type, counts down,
/// and closes when the phone approves. Works from the couch: A to retry or copy, B to cancel.
/// </summary>
public sealed partial class PhoneSignInViewModel : ObservableObject
{
    private CancellationTokenSource? _cts;
    private DispatcherTimer? _countdown;
    private DateTimeOffset _expires;

    /// <summary>Raised on the UI thread once an account has connected.</summary>
    public event Action<IAccountProvider>? Connected;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRequesting), nameof(IsWaiting), nameof(IsDone), nameof(IsFailed))]
    public partial PhoneSignInState State { get; set; }
    public bool IsRequesting => State == PhoneSignInState.Requesting;
    public bool IsWaiting => State == PhoneSignInState.Waiting;
    public bool IsDone => State == PhoneSignInState.Done;
    public bool IsFailed => State == PhoneSignInState.Failed;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Hint), nameof(DoneText))] public partial IAccountProvider? Provider { get; set; }
    public string Title => Provider is null ? "" : $"Connect {Provider.Name}";
    /// <summary>Which account to use, in a word.</summary>
    public string Hint => Provider?.Id switch
    {
        "xbox" => "Use the Microsoft account you use on your Xbox. Your password never goes through Vexel.",
        "twitch" => "Use the Twitch account you stream from. Vexel only asks to read your stream key.",
        "youtube" => "Use the Google account of your YouTube channel. Vexel only asks to read your live stream settings.",
        _ => "Your password never goes through Vexel.",
    };
    public string DoneText => Provider?.UserName is { Length: > 0 } n ? $"Connected as {n}" : "Connected";

    [ObservableProperty] public partial string UserCode { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShortUri))] public partial string VerificationUri { get; set; } = "";
    /// <summary>"microsoft.com/link": the page without https://www.</summary>
    public string ShortUri => VerificationUri.Replace("https://", "").Replace("http://", "").Replace("www.", "").TrimEnd('/');
    [ObservableProperty] public partial string QrText { get; set; } = "";
    /// <summary>The QR code fills the code in itself (no typing on the phone).</summary>
    [ObservableProperty] public partial bool QrHasCode { get; set; }
    [ObservableProperty] public partial string ExpiresText { get; set; } = "";
    [ObservableProperty] public partial string Error { get; set; } = "";
    [ObservableProperty] public partial bool Copied { get; set; }

    /// <summary>Opens the dialog and signs in to <paramref name="provider"/>; returns when it's connected, cancelled or failed.</summary>
    public async Task ConnectAsync(IAccountProvider provider)
    {
        Stop();
        Provider = provider;
        IsOpen = true;
        await RunAsync();
    }

    private async Task RunAsync()
    {
        if (Provider is not { } provider) return;
        _cts = new CancellationTokenSource();
        var cts = _cts;
        Error = "";
        UserCode = "";
        State = PhoneSignInState.Requesting;
        try
        {
            await provider.ConnectAsync(a => Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested) return;
                UserCode = a.UserCode;
                VerificationUri = a.VerificationUri;
                QrText = a.QrText;
                QrHasCode = a.VerificationUriComplete is not null;
                _expires = a.Expires;
                StartCountdown();
                State = PhoneSignInState.Waiting;
            }), cts.Token);
            StopCountdown();
            State = PhoneSignInState.Done;
            OnPropertyChanged(nameof(DoneText));
            Connected?.Invoke(provider);
            await Task.Delay(1400, CancellationToken.None);
            if (_cts == cts && State == PhoneSignInState.Done) Close();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { StopCountdown(); }
        catch (TimeoutException) { Fail("The code expired before it was approved. Get a new code and try again."); }
        catch (AccountException ex) { Fail(ex.Message); }
        catch (Exception ex) { Fail(PlayerSession.Friendly(ex)); }
    }

    [RelayCommand] private Task TryAgain() => RunAsync();

    [RelayCommand] private void OpenLink() { if (QrText.Length > 0) Platform.Open(QrText); }

    [RelayCommand]
    private async Task CopyCode()
    {
        await Platform.CopyAsync(UserCode);
        Copied = true;
        await Task.Delay(1500);
        Copied = false;
    }

    /// <summary>Cancel (or close once done): B on the controller, Escape, or the button.</summary>
    [RelayCommand]
    public void Close()
    {
        Stop();
        IsOpen = false;
    }

    private void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        StopCountdown();
    }

    private void Fail(string message)
    {
        StopCountdown();
        Error = message;
        State = PhoneSignInState.Failed;
    }

    private void StartCountdown()
    {
        _countdown?.Stop();
        _countdown = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateExpires());
        _countdown.Start();
        UpdateExpires();
    }

    private void StopCountdown() { _countdown?.Stop(); _countdown = null; }

    private void UpdateExpires()
    {
        var left = _expires - DateTimeOffset.UtcNow;
        ExpiresText = left > TimeSpan.Zero ? $"Code expires in {left:m\\:ss}" : "Code expired";
    }
}
