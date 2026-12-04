using System.Net;
using XStream.Core.Audio;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.PlayStation;
using XStream.Core.Rtp;
using XStream.Core.Stability;
using XStream.Core.Video;
using XStream.Core.Xbox;

namespace XStream.Player;

public sealed record PlayStationOptions
{
    public required PsRegisteredConsole Console { get; init; }
    public required IPAddress Address { get; init; }
    /// <summary>The PSN account ID (base64), sent with the session when known.</summary>
    public string? AccountId { get; init; }
    /// <summary>Starts the helper (testing: a pretend one); null for vexel-ps itself.</summary>
    public Func<PsHelperClient>? Helper { get; init; }
    public AppSettings Settings { get; init; } = new();
    public bool Fullscreen { get; init; }
    public WindowPlace? Place { get; init; }
    public bool StartHidden { get; init; } = true;
    /// <summary>No window, sound or controller: connect and count frames (testing).</summary>
    public bool Headless { get; init; }
    public bool HardwareDecode { get; init; } = true;
    /// <summary>Where the console answers discovery (testing); null for the real port.</summary>
    public PsEndpoints? Ports { get; init; }
    /// <summary>Wake it first if it's in rest mode (the helper does it with the pairing keys).</summary>
    public bool Wake { get; init; } = true;
    /// <summary>The controllers (testing: a pretend backend, used even when <see cref="Headless"/>); null for the real ones.</summary>
    public Func<IGamepadBackend>? Backend { get; init; }
    /// <summary>The system's sound outputs, where a DualSense on USB shows up (testing); null for SDL's list.</summary>
    public Func<IReadOnlyList<string>>? SoundOutputs { get; init; }
    /// <summary>Opens the DualSense's sound card for haptics (testing: a recorder); null for SDL audio.</summary>
    public Func<string, IHapticsSink>? HapticsSink { get; init; }
}

/// <summary>
/// Streaming a PlayStation: the picture, sound and rumble come from <see cref="PsStream"/> (the vexel-ps helper), and this device's
/// controller goes back as a DualSense (see <see cref="PsInputMap"/>), motion included. A DualSense gets the game's
/// adaptive triggers, lightbar and player lights (<see cref="DualSenseFx"/>) and its haptics (on USB; rumble otherwise,
/// <see cref="HapticsOutput"/>); the mute button turns the microphone on and off. Same window, decoder, overlay and
/// sound as an Xbox stream, in its own small session like <see cref="GuestSession"/>, so the Xbox path is untouched.
/// <see cref="Run"/> blocks on the main thread.
/// </summary>
public sealed class PlayStationSession
{
    private readonly ManualResetEventSlim _stop = new();

    public event Action<PlayerStage, string>? StageChanged;
    public event Action<string>? Log;
    public event Action<LiveStats>? Stats;
    /// <summary>Raw numbers once a second (the CLI prints them).</summary>
    public event Action<PsStreamStats>? StreamStats;

    public PlayerStage Stage { get; private set; } = PlayerStage.Starting;
    public WindowPlace? LastWindow { get; private set; }
    private long _ticks;
    public long MainLoopTicks => Interlocked.Read(ref _ticks);
    public bool InMainLoop { get; private set; }
    private PsStream? _rp;

    public void Stop() => _stop.Set();

    private StreamOverlay? _overlay;
    /// <summary>"More settings…" in the stream menu: the launcher should show its Settings over the stream.</summary>
    public event Action? MoreSettingsRequested;
    /// <summary>"Browse Vexel" in the stream menu: the launcher should come forward (the stream goes to the mini player).</summary>
    public event Action<bool>? BrowseRequested;
    /// <summary>Back from the launcher (its Settings closed, or browsing ended): the controller is the game's again.</summary>
    public event Action? ReturnedToGame;
    /// <summary>The launcher is done: give the controller back to the game and bring the stream forward.</summary>
    public void ReturnToGame() => _overlay?.ComeBack();
    /// <summary>Browsing Vexel: the launcher's controller focus is on (or off) the floating mini player.</summary>
    public void PipFocus(bool on) => _overlay?.SetPipFocus(on);

    /// <summary>Put the console in rest mode and end the stream (any thread).</summary>
    public void Standby() { _rp?.Standby(); }

    private void SetStage(PlayerStage s, string m) { Stage = s; StageChanged?.Invoke(s, m); }

    public int Run(PlayStationOptions o)
    {
        var live = o.Settings;
        string name = o.Console.Name;
        string? endMessage = null;
        bool failed = false, firstPicture = false;
        SetStage(PlayerStage.Starting, "Getting ready");

        // Rest mode: wake it and wait until it answers as on.
        if (o.Wake)
            try
            {
                var now = PsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(1.5), o.Address, o.Ports).GetAwaiter().GetResult().FirstOrDefault();
                if (now?.Power == PsPower.Standby)
                {
                    SetStage(PlayerStage.WakingConsole, $"Waking {name}");
                    PsRemote.WakeAsync(o.Address, o.Console, o.Helper).GetAwaiter().GetResult();
                    if (PsDiscovery.WaitUntilOnAsync(o.Address, TimeSpan.FromSeconds(30), o.Ports).GetAwaiter().GetResult() is null)
                        Log?.Invoke("The console didn't say it was on after 30 s: trying anyway");
                }
            }
            catch (Exception ex) when (ex is PsException or System.Net.Sockets.SocketException) { Log?.Invoke("Wake: " + ex.Message); }

        using var rp = _rp = new PsStream();
        rp.Log += m => Log?.Invoke(m);

        VideoWindow? window = null;
        FrameMailbox? mailbox = null;
        StreamOverlay? overlay = null;
        VideoPipeline? video = null;
        bool psHdr = false;
        var buffer = new PlayoutBuffer<AccessUnit> { TargetDelayMs = live.Profile switch { StreamProfile.Competitive => 0, StreamProfile.Smooth => 40, _ => 8 } };
        if (!o.Headless)
            try
            {
                mailbox = new FrameMailbox();
                window = new VideoWindow(mailbox, () => rp.NowMs, new VideoWindowOptions
                {
                    Title = "Vexel: " + name, Fullscreen = o.Fullscreen, StartHidden = o.StartHidden,
                    X = o.Place?.X, Y = o.Place?.Y,
                    Width = o.Place is { W: >= 320 } p ? p.W : 1280, Height = o.Place is { H: >= 200 } q ? q.H : 720,
                });
                window.Sharpen = (int)live.Clarity;
                window.Enhance = live.Enhance;
                window.HdrBoost = live.HdrBoost;
                window.Scaling = live.Scaling;
                overlay = _overlay = new StreamOverlay(name, live, o.Fullscreen);
                window.Overlay = overlay;
                window.KeyDown = overlay.OnKey;
                window.KeyUp = overlay.OnKeyUp;
                window.Click = overlay.OnClick;
                overlay.DisconnectRequested += Stop;
                overlay.MoreSettingsRequested += () => MoreSettingsRequested?.Invoke();
                overlay.BrowseRequested += quick => BrowseRequested?.Invoke(quick);
                overlay.CameBack += () => ReturnedToGame?.Invoke();
                // HDR from a PS5 (HEVC, PQ) when this screen can show it: decided now, before connecting.
                psHdr = live.Hdr && o.Console.Kind == PsConsoleKind.PS5 && window is { CanShowHdr: true, DisplayIsHdr: true } && VideoDecoder.CanDecodeHevc;
                window.HdrContent = psHdr;
                if (psHdr) Log?.Invoke("HDR: asking the PS5 for HEVC HDR");
                video = new VideoPipeline(buffer, VideoDecoder.Create(o.HardwareDecode, window.D3D11Device, psHdr ? VideoCodec.Hevc : VideoCodec.H264), mailbox, () => rp.NowMs);
                var win = window;
                video.FormatChanged = f => { win.Format = f; Log?.Invoke("Video stream: " + f); };
                window.FirstPicture += () => { firstPicture = true; SetStage(PlayerStage.Streaming, $"Streaming {name}. Press Esc or hold {{view}} + {{menu}} for the menu."); };
                // XSTREAM_SCREENSHOT=file.png;seconds (testing): capture what the window shows, overlay included.
                foreach (var shot in (Environment.GetEnvironmentVariable("XSTREAM_SCREENSHOT") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
                    if (shot.Split(';') is [var shotPath, var shotAt])
                        _ = Task.Delay(TimeSpan.FromSeconds(double.Parse(shotAt, System.Globalization.CultureInfo.InvariantCulture)))
                            .ContinueWith(_ => win.RequestScreenshot((px, w, h) => { Screenshots.SaveWithOverlay(px, w, h, overlay, shotPath); Log?.Invoke("Screenshot: " + shotPath); }));
            }
            catch (Exception ex)
            {
                Log?.Invoke("No video window (" + ex.Message + "). Install FFmpeg + SDL2.");
                window?.Dispose(); window = null; mailbox = null; overlay = null; video = null;
            }
        AudioPlayer? audio = null;
        if (!o.Headless && live.Audio)
            try { audio = new AudioPlayer { Volume = Math.Clamp(live.Volume, 0, 100) / 100f, TargetMs = 50 }; }
            catch (Exception ex) { Log?.Invoke("No sound (" + ex.Message + ")"); }

        // The controller: this device's own button layout first (Mapping), then Xbox layout to DualSense.
        IGamepadBackend? backend = null;
        InputPump? pump = null;
        DualSenseFx? ds = null;
        int lastPad = 0;
        // The microphone: the mute button (or F9, or the mic button) turns it on and off; the mute light shows it.
        bool micAvailable = live.Microphone || live.DualSense.Microphone, micMuted = !(live.Microphone && !live.PushToTalk), micHeld = false;
        Microphone? mic = null;
        var micEnc = new PsMicEncoder();
        bool micSent = false, micStarted = false;
        object micLock = new();
        void MicPress(bool down)
        {
            if (!micAvailable) { StreamLink.Mic(down); return; }
            if (live.PushToTalk) { StreamLink.Mic(down); micHeld = down; ApplyMic(); return; }
            if (!down) return;
            micMuted = !micMuted;
            overlay?.ShowToast(micMuted ? "Microphone muted" : "Microphone on", 1500, micMuted ? ToastKind.Warn : ToastKind.Good);
            Log?.Invoke(micMuted ? "Microphone muted" : "Microphone unmuted");
            StreamLink.Mic(down, micMuted);
            ApplyMic();
        }
        if (!o.Headless || o.Backend is not null)
            try
            {
                backend = o.Backend?.Invoke() ?? GamepadBackends.CreateDefault(needExtras: live.NeedsControllerExtras);
                backend.EnableMotion(true); // the console gets the real gyro and accelerometer (motion controls)
                ds = new DualSenseFx(backend, () => live.DualSense);
                var ctl = live.DefaultController;
                var router = new HostPadRouter(_ => false) { Menu = overlay is null ? null : f => overlay.OnPad(f, backend) };
                var kbm = KeyboardMouseInput.FromSettings(live);
                if (overlay is not null) { kbm.Blocked = () => overlay.HoldsInput; if (window is not null) window.Input = kbm; }
                var b = backend;
                var fx = ds;
                pump = new InputPump(backend, new InputOptions
                {
                    NexusComboMs = 0, Mapping = ControllerMapping.Parse(ctl.ButtonMapping), MicButton = live.MicButton,
                    Gyro = ctl.GyroAim ? new GyroAim(ctl.GyroSensitivity) : null, GyroHold = ctl.GyroHoldButton, KeyboardMouse = kbm,
                }, frame =>
                {
                    if (router.Route(frame) is not { Length: > 0 } f) return;
                    lastPad = f[0].Index;
                    fx.Pad = lastPad;
                    rp.SendInput(PsInputMap.From(f[0], b.Extras(f[0].Index)));
                })
                {
                    MicButtonChanged = MicPress,
                    MuteButtonChanged = MicPress,
                    BackPaddles = BackPaddles.Read,
                };
                Log?.Invoke($"Controller: {backend.Name}, {ctl.Summary}");
            }
            catch (Exception ex) { Log?.Invoke("No controller (" + ex.Message + "): watching only."); }
        if (overlay is not null)
        {
            overlay.SettingsChanged += change =>
            {
                var next = change(AppSettings.Load());
                try { next.Save(); } catch (IOException) { }
                live = next;
                overlay.Sync(next);
                if (audio is not null) audio.Volume = Math.Clamp(next.Volume, 0, 100) / 100f;
                micAvailable = live.Microphone || live.DualSense.Microphone;
                pump?.SetMicButton(live.MicButton);
                ds?.Refresh();
                ApplyMic();
            };
            overlay.MicKey += MicPress;
        }

        // The game's DualSense effects, and its haptics (the DualSense's actuators on USB, rumble otherwise).
        var haptics = new HapticsOutput(backend, () => live.DualSense, () => lastPad, () => Math.Clamp(live.RumbleStrength, 0, 100) / 100f,
            o.SoundOutputs ?? DualSenseHapticsPlayer.Outputs, o.HapticsSink ?? (name => new DualSenseHapticsPlayer(name)));
        rp.TriggerEffects += (l, r) => ds?.ConsoleTriggers(l, r);
        rp.Led += (r, g, b) => ds?.ConsoleLed(r, g, b);
        rp.PlayerIndex += i => ds?.ConsolePlayerIndex(i);
        rp.Intensity += (h, t) => { ds?.ConsoleIntensity(h, t); if (h is { } hv) haptics.ConsoleIntensity = hv; };
        bool hapticsLogged = false;
        rp.Haptics += pcm =>
        {
            haptics.Push(pcm);
            if (hapticsLogged) return;
            hapticsLogged = true;
            Log?.Invoke(haptics.Route == HapticsRoute.Actuators ? "Haptics: the DualSense's own actuators (USB)"
                : "Haptics: as rumble (" + (backend?.Extras(lastPad).Link ?? XStream.Core.Input.PadLink.Unknown) switch
                    { XStream.Core.Input.PadLink.Bluetooth => "Bluetooth", XStream.Core.Input.PadLink.Usb => "USB, no sound card found", _ => "no DualSense sound card" } + ")");
        };

        // The microphone for the console: opened the first time it's unmuted, encoded for Remote Play (PsMicEncoder).
        void ApplyMic()
        {
            lock (micLock)
            {
                if (!micStarted) return; // not connected yet
                bool live_ = micAvailable && (live.PushToTalk ? micHeld : !micMuted);
                ds?.MicLed(micAvailable ? !live_ : null);
                if (live_ != micSent) { rp.SetMic(live_); micSent = live_; }
                if (!live_ || mic is not null || o.Headless) return;
                try
                {
                    var m = new Microphone();
                    m.Pcm += pcm =>
                    {
                        if (!micSent) return;
                        foreach (var packet in micEnc.Encode(pcm)) rp.SendMic(packet);
                    };
                    m.Start(Microphone.Pick(live.MicDevice, live.DualSense.Microphone, Microphone.Devices()));
                    mic = m;
                    Log?.Invoke("Microphone on (" + m.DeviceInfo + ")");
                }
                catch (Exception ex) { Log?.Invoke("Microphone: " + ex.Message); overlay?.ShowToast("No microphone found", 2500, ToastKind.Warn); }
            }
        }

        rp.Frame += (data, ts, key) =>
        {
            double now = rp.NowMs;
            buffer.Enqueue(new AccessUnit(data, ts, key, now), ts, now);
            video?.Notify();
        };
        rp.Audio += (opus, seq) => audio?.Push(opus, seq);
        rp.Rumble += (low, high) =>
        {
            float k = Math.Clamp(live.RumbleStrength, 0, 100) / 100f;
            backend?.Rumble(lastPad, low * k, high * k, 0, 0, 250);
        };
        rp.Ended += (why, bad) =>
        {
            endMessage = why;
            failed = bad && !firstPicture;
            overlay?.ShowToast(why, 3500, bad ? ToastKind.Bad : ToastKind.Warn);
            _ = Task.Delay(o.Headless ? 0 : 3000).ContinueWith(_ => Stop());
        };

        SetStage(PlayerStage.Connecting, $"Connecting to {name}");
        try
        {
            rp.ConnectAsync(o.Address, o.Console, new PsStreamOptions
            {
                Kbps = (int)Math.Clamp(live.MaxMbps * 1000, 2_000, 40_000), AccountId = o.AccountId, Haptics = true,
                Codec = psHdr ? "hevc_hdr" : "h264",
                Width = live.Resolution == StreamResolution.R720 ? 1280 : 1920, Height = live.Resolution == StreamResolution.R720 ? 720 : 1080,
            }, o.Helper).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is PsException or IOException or System.Net.Sockets.SocketException)
        {
            haptics.Dispose(); pump?.Dispose(); video?.Dispose(); audio?.Dispose(); window?.Dispose();
            SetStage(PlayerStage.Failed, ex.Message);
            return 1;
        }
        SetStage(window is null ? PlayerStage.Streaming : PlayerStage.StartingVideo, window is null ? $"Connected to {name} (no picture)" : "Starting the picture");
        ds?.BeginConsole();
        if (rp.Protocol >= 2) { lock (micLock) micStarted = true; ApplyMic(); }
        else if (micAvailable) Log?.Invoke("Microphone: this PlayStation helper is too old for it");
        video?.Start();
        pump?.Start();

        double lastStats = 0;
        void EverySecond()
        {
            var s = rp.TakeStats();
            StreamStats?.Invoke(s);
            var l = new LiveStats
            {
                TimeS = rp.NowMs / 1000, Mbps = s.Kbps / 1000, LossPct = s.LossPct, Link = "Connected",
                Verdict = $"{name} · {s.LossPct:F1}% loss · {s.FramesRecovered} frames rebuilt", Pads = pump?.Stats().PadsConnected ?? 0,
                PingMs = s.RttMs,
            };
            if (window is not null && video is not null)
            {
                var d = window.TakeStats();
                var (vw, vh) = window.VideoSize;
                l = l with
                {
                    Fps = d.Fps, NetToScreenP50Ms = d.ArrivalToPresentP50Ms, NetToScreenP99Ms = d.ArrivalToPresentP99Ms, DecodeMs = video.DecodeP50Ms,
                    VideoWidth = vw, VideoHeight = vh, AudioQueuedMs = audio?.QueuedMs ?? 0,
                };
                overlay?.UpdateStats(l, (vw, vh));
            }
            if (video?.TakeDecodeError() == true) rp.RequestKeyframe();
            Stats?.Invoke(l);
        }

        if (window is not null)
        {
            window.Run(() =>
            {
                Interlocked.Increment(ref _ticks); InMainLoop = true;
                overlay?.Apply(window);
                if (overlay is not null) ds?.Pause(overlay.HoldsInput); // the stream menu: triggers slack while it's open
                if (rp.NowMs - lastStats >= 1000) { lastStats = rp.NowMs; EverySecond(); }
                return !_stop.IsSet;
            });
            if (window.QuitRequested) Stop();
        }
        else
            while (!_stop.Wait(50))
            {
                Interlocked.Increment(ref _ticks); InMainLoop = true;
                if (rp.NowMs - lastStats >= 1000) { lastStats = rp.NowMs; EverySecond(); }
            }
        InMainLoop = false;

        window?.Hide(); // off the screen at once: Vexel comes back while it shuts down
        SetStage(PlayerStage.Stopping, "Ending the stream");
        mic?.Dispose();
        haptics.Dispose();
        ds?.Reset();
        pump?.Dispose();
        video?.Dispose();
        audio?.Dispose();
        LastWindow = window?.WindowedRect is { } r ? new WindowPlace(r.X, r.Y, r.W, r.H) : null;
        window?.Dispose();
        SetStage(failed ? PlayerStage.Failed : PlayerStage.Ended, endMessage ?? "Stream ended");
        return failed ? 1 : 0;
    }
}
