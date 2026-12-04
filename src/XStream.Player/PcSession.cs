using XStream.Core.Audio;
using XStream.Core.Captures;
using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Pc;
using XStream.Core.Rtp;
using XStream.Core.Stability;
using XStream.Core.Video;
using XStream.Core.Xbox;

namespace XStream.Player;

public sealed record PcOptions
{
    public required PcHost Host { get; init; }
    public int AppId { get; init; }
    public string AppName { get; init; } = "";
    public AppSettings Settings { get; init; } = new();
    public bool Fullscreen { get; init; }
    public WindowPlace? Place { get; init; }
    /// <summary>Keep the window hidden until the first picture (the launcher shows its connecting screen meanwhile).</summary>
    public bool StartHidden { get; init; } = true;
    /// <summary>No window, sound or controller: connect and count frames (testing).</summary>
    public bool Headless { get; init; }
    public bool HardwareDecode { get; init; } = true;
    /// <summary>Quit a different app that's running on the PC instead of failing.</summary>
    public bool QuitOther { get; init; }
    /// <summary>Where this device's GameStream identity lives (tests use their own; null: ~/.xstream/pc).</summary>
    public string? IdentityRoot { get; init; }
    /// <summary>Testing: end after this many seconds of streaming (0: no limit).</summary>
    public double Seconds { get; init; }
    /// <summary>Testing: open the stream menu this long after the first picture (0: never).</summary>
    public double OpenMenuAfterSeconds { get; init; }
}

/// <summary>
/// Streaming a gaming PC (Sunshine / GameStream): the picture, sound and rumble come from <see cref="PcStreamClient"/>,
/// and the controllers, keyboard and mouse go back to it. Same window, decoder, overlay (stream menu, stats,
/// screenshots, instant replay), sound and controller mapping as a console stream; a PC gets a real keyboard and
/// mouse (the stream window's keys and mouse go to it as themselves once the picture is clicked).
/// <see cref="Run"/> blocks on the main thread.
/// </summary>
public sealed class PcSession
{
    private readonly ManualResetEventSlim _stop = new();

    public event Action<PlayerStage, string>? StageChanged;
    public event Action<string>? Log;
    public event Action<LiveStats>? Stats;
    public event Action? MoreSettingsRequested;
    /// <summary>"Browse Vexel" in the stream menu: the launcher should come forward (the stream goes to the mini player).</summary>
    public event Action<bool>? BrowseRequested;
    public event Action? ReturnedToGame;
    /// <summary>Raw numbers once a second (the CLI prints them).</summary>
    public event Action<PcStreamStats>? ClientStats;

    public PlayerStage Stage { get; private set; } = PlayerStage.Starting;
    public WindowPlace? LastWindow { get; private set; }
    private long _ticks;
    public long MainLoopTicks => Interlocked.Read(ref _ticks);
    public bool InMainLoop { get; private set; }
    /// <summary>Frames that reached the decoder (headless runs count them).</summary>
    public long Frames => Interlocked.Read(ref _frames);
    private long _frames;

    public void Stop() => _stop.Set();
    /// <summary>The launcher's Settings were closed: back to the game.</summary>
    public void ReturnToGame() => _overlay?.ComeBack();
    /// <summary>Browsing Vexel: the launcher's controller focus is on (or off) the floating mini player.</summary>
    public void PipFocus(bool on) => _overlay?.SetPipFocus(on);
    private StreamOverlay? _overlay;

    private void SetStage(PlayerStage s, string m) { Stage = s; StageChanged?.Invoke(s, m); }

    /// <summary>
    /// What to ask the PC for. A PC encodes whatever it's asked, so Max (and Auto) ask for this screen's own resolution
    /// and refresh rate (up to 4K and 120 Hz), so the picture is pixel-sharp; 1080p and 720p ask for those. The bitrate
    /// comes from the settings, raised a little for big pictures.
    /// </summary>
    public static PcLaunchOptions LaunchFor(AppSettings s, (int Width, int Height, int Hz)? display = null)
    {
        var (w, h) = s.Resolution switch
        {
            StreamResolution.R720 => (1280, 720),
            StreamResolution.R1080 => (1920, 1080),
            _ => display is { } d ? FitDisplay(d.Width, d.Height) : (1920, 1080),
        };
        // 120 Hz screens get 120 fps up to 1440p; beyond that, 60 (H.264 decoders top out around 4K60).
        int fps = display is { Hz: >= 50 } dd ? Math.Min(dd.Hz, w * h > 2560 * 1440 ? 60 : 120) : 60;
        double pixels = w * (double)h * fps / (1920.0 * 1080 * 60);
        int floorKbps = (int)(10_000 * Math.Clamp(pixels, 1, 4));
        int kbps = (int)Math.Clamp(Math.Min(s.MaxMbps * 1000, Math.Max(s.StartMbps * 1000, floorKbps)), 2_000, 150_000);
        return new PcLaunchOptions { Width = w, Height = h, Fps = fps, BitrateKbps = kbps };
    }

    /// <summary>A screen's size as a stream size: at most 4K worth of pixels (keeping its shape), at least 720 high, even numbers.</summary>
    public static (int Width, int Height) FitDisplay(int width, int height)
    {
        if (width <= 0 || height <= 0) return (1920, 1080);
        double k = Math.Min(1, Math.Sqrt(3840.0 * 2160 / ((double)width * height)));
        if (height * k < 720) k = 720.0 / height;
        int w = (int)Math.Round(width * k) & ~1, h = (int)Math.Round(height * k) & ~1;
        return (w, h);
    }

    public int Run(PcOptions o)
    {
        var live = o.Settings;
        string pcName = o.Host.Name.Length > 0 ? o.Host.Name : o.Host.Address;
        string title = o.AppName.Length > 0 ? o.AppName : pcName;
        string? ended = null;
        bool firstPicture = false, failed = false;
        SetStage(PlayerStage.Starting, "Getting ready");
        if (o.Host.ServerCertPem is null)
        {
            SetStage(PlayerStage.Failed, $"Pair with {pcName} first (PCs page, Pair)");
            return 1;
        }

        var identity = PcIdentity.LoadOrCreate(o.IdentityRoot);
        using var api = new GameStreamClient(identity, o.Host.Address, o.Host.HttpPort, o.Host.HttpsPort, o.Host.ServerCertPem);
        using var client = new PcStreamClient();
        client.Log += m => Log?.Invoke(m);

        // Picture: frames -> playout buffer -> decoder -> window (the same path as a console stream).
        VideoWindow? window = null;
        FrameMailbox? mailbox = null;
        StreamOverlay? overlay = null;
        VideoPipeline? video = null;
        KeyboardMouseInput? kbm = null;
        var replay = live.InstantReplay && !o.Headless ? new ReplayBuffer(Math.Clamp(live.ReplaySeconds, 10, 120)) : null;
        var buffer = new PlayoutBuffer<AccessUnit> { TargetDelayMs = live.Profile switch { StreamProfile.Competitive => 0, StreamProfile.Smooth => 30, _ => 4 } };
        if (!o.Headless)
        {
            try
            {
                mailbox = new FrameMailbox();
                window = new VideoWindow(mailbox, () => client.NowMs, new VideoWindowOptions
                {
                    Title = $"Vexel: {title}", Fullscreen = o.Fullscreen, VSync = live.VSync, StartHidden = o.StartHidden,
                    X = o.Place?.X, Y = o.Place?.Y,
                    Width = o.Place is { W: >= 320 } p ? p.W : 1280, Height = o.Place is { H: >= 200 } q ? q.H : 720,
                });
                window.Sharpen = (int)live.Clarity;
                window.Enhance = live.Enhance;
                window.Scaling = live.Scaling;
                window.ColorFilter = live.ColorFilter;
                window.HdrBoost = live.HdrBoost;
                window.ColorFilterStrength = live.ColorFilterStrength;
                overlay = _overlay = new StreamOverlay(pcName, live, o.Fullscreen, clips: replay is not null);
                window.Overlay = overlay;
                window.KeyDown = overlay.OnKey;
                window.KeyUp = overlay.OnKeyUp;
                window.Click = overlay.OnClick;
                overlay.DisconnectRequested += Stop;
                overlay.MoreSettingsRequested += () => MoreSettingsRequested?.Invoke();
                overlay.BrowseRequested += quick => BrowseRequested?.Invoke(quick);
                overlay.CameBack += () => ReturnedToGame?.Invoke();
                video = new VideoPipeline(buffer, VideoDecoder.Create(o.HardwareDecode, window.D3D11Device), mailbox, () => client.NowMs);
                var win = window; var ov = overlay;
                video.FormatChanged = f => { win.Format = f; Log?.Invoke("Video stream: " + f); };
                if (replay is not null) video.Tap = au => replay.AddVideo(au.Data, au.IsKeyframe);
                window.FirstPicture += () =>
                {
                    firstPicture = true;
                    SetStage(PlayerStage.Streaming, $"Streaming {title}. Click the picture for keyboard and mouse; Esc or hold {{view}} + {{menu}} for the menu.");
                    if (o.OpenMenuAfterSeconds > 0) _ = Task.Delay(TimeSpan.FromSeconds(o.OpenMenuAfterSeconds)).ContinueWith(_ => ov.OnKey(27));
                };

                // A PC gets a real keyboard and mouse: keys and the mouse go to it as themselves while the picture has
                // the pointer (click to capture, Esc held / the menu to let go). The controller keeps working alongside.
                var km = kbm = KeyboardMouseInput.FromSettings(live with { KeyboardMouse = KeyboardMouseMode.On, KeyboardMouseNative = true });
                km.Blocked = () => ov.HoldsInput || win.IsMiniPlayer;
                var keys = new PcKeys(client);
                km.NativeKeys = keys.Send;
                km.NativeMouse = keys.Mouse;
                ov.EscGoesToGame = () => km.Captured && km.Active;
                ov.EscTapped += () => { keys.Send([(0x1B, true)]); _ = Task.Delay(60).ContinueWith(_ => keys.Send([(0x1B, false)])); };
                km.Hint += () => ov.ShowToast("Click the picture to use your keyboard and mouse on the PC. Hold Esc for the menu", 5000);
                ov.MicKey += down => StreamLink.Mic(down); // a voice party's mute (the PC has no microphone from us)
                window.Input = km;
                window.TextInput = t => { if (ov.Typing) ov.OnText(t); };

                if (replay is not null)
                    overlay.SaveClipRequested += () => Task.Run(() =>
                    {
                        try
                        {
                            var path = Clips.NewPath(pcName);
                            double secs = replay.SaveTo(path);
                            if (secs <= 0) { File.Delete(path); ov.ShowToast("Nothing to save yet", 2500, ToastKind.Warn); return; }
                            CaptureNotes.Write(path, CaptureKind.Clip, pcName, null, title, seconds: secs);
                            ov.ShowToast($"Saved the last {secs:F0} s to Videos › Vexel");
                            Log?.Invoke($"Clip: {path} ({secs:F1} s)");
                        }
                        catch (Exception ex) { ov.ShowToast("Couldn't save the clip", 3000, ToastKind.Bad); Log?.Invoke("Clip failed: " + ex.Message); }
                    });
                overlay.ScreenshotRequested += () => win.RequestScreenshot((px, w, h) => Task.Run(() =>
                {
                    try
                    {
                        var path = Screenshots.Save(px, w, h, pcName);
                        CaptureNotes.Write(path, CaptureKind.Screenshot, pcName, null, title, width: w, height: h);
                        ov.ShowToast("Screenshot saved to Pictures › Vexel");
                        Log?.Invoke("Screenshot: " + path);
                    }
                    catch (Exception ex) { ov.ShowToast("Couldn't save the screenshot"); Log?.Invoke("Screenshot failed: " + ex.Message); }
                }));
                // XSTREAM_SCREENSHOT=file.png;seconds (testing): capture what the window shows, overlay included.
                foreach (var shot in (Environment.GetEnvironmentVariable("XSTREAM_SCREENSHOT") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
                    if (shot.Split(';') is [var shotPath, var shotAt])
                        _ = Task.Delay(TimeSpan.FromSeconds(double.Parse(shotAt, System.Globalization.CultureInfo.InvariantCulture)))
                            .ContinueWith(_ => win.RequestScreenshot((px, w, h) => { Screenshots.SaveWithOverlay(px, w, h, ov, shotPath); Log?.Invoke("Screenshot: " + shotPath); }));
            }
            catch (Exception ex)
            {
                Log?.Invoke("No video window (" + ex.Message + "). Install FFmpeg + SDL2.");
                window?.Dispose(); window = null; mailbox = null; overlay = _overlay = null; video = null; kbm = null;
            }
        }

        AudioPlayer? audio = null;
        if (!o.Headless && live.Audio)
            try
            {
                audio = new AudioPlayer
                {
                    Volume = Math.Clamp(live.Volume, 0, 100) / 100f,
                    TargetMs = live.Profile switch { StreamProfile.Competitive => 30, StreamProfile.Smooth => 80, _ => 40 },
                };
            }
            catch (Exception ex) { Log?.Invoke("No sound (" + ex.Message + ")"); }

        // Controllers: every connected pad, each as its own controller on the PC (with this device's button layout).
        IGamepadBackend? backend = null;
        InputPump? pump = null;
        DualSenseFx? ds = null;
        int padMask = 1;
        // A PlayStation controller's touchpad as the PC's mouse (per pad), and which buttons it holds down.
        var touchpads = new TouchpadMouse[16];
        var touchButtons = new (bool Left, bool Right)[16];
        var arrived = new bool[16];
        arrived[0] = true; // the client announces pad 0 when it connects
        if (!o.Headless)
            try
            {
                backend = GamepadBackends.CreateDefault(needExtras: live.NeedsControllerExtras);
                var b = backend;
                var fx = ds = new DualSenseFx(backend, () => live.DualSense);
                var ctl = live.DefaultController;
                var router = new HostPadRouter(_ => false) { Menu = overlay is null ? null : f => overlay.OnPad(f, backend) };
                // The touchpad as a mouse: movement, the wheel and the two buttons; its click isn't View then.
                GamepadState Touchpad(GamepadState s)
                {
                    if (s.Index >= 16 || !live.DualSense.TouchpadMouse) return s;
                    var e = b.Extras(s.Index);
                    if (e.Kind != PadKind.PlayStation) return s;
                    var t = (touchpads[s.Index] ??= new TouchpadMouse()).Update(e);
                    if (t.Dx != 0 || t.Dy != 0) client.SendMouseMove(t.Dx, t.Dy);
                    if (t.Wheel != 0) client.SendWheel(t.Wheel);
                    var held = touchButtons[s.Index];
                    if (t.Left != held.Left) client.SendMouseButton(PcInput.ButtonLeft, t.Left);
                    if (t.Right != held.Right) client.SendMouseButton(PcInput.ButtonRight, t.Right);
                    touchButtons[s.Index] = (t.Left, t.Right);
                    return s with { Buttons = TouchpadMouse.WithoutClick(s.Buttons, e) };
                }
                pump = new InputPump(backend, new InputOptions
                {
                    NexusComboMs = 0, Mapping = ControllerMapping.Parse(ctl.ButtonMapping), MicButton = live.MicButton,
                    Gyro = ctl.GyroAim ? new GyroAim(ctl.GyroSensitivity) : null, GyroHold = ctl.GyroHoldButton, KeyboardMouse = kbm,
                }, frame =>
                {
                    if (router.Route(frame) is not { Length: > 0 } f) return;
                    int mask = 0;
                    foreach (var s in f) if (s.Index < 16) mask |= 1 << s.Index;
                    padMask = mask == 0 ? 1 : mask;
                    foreach (var s in f)
                    {
                        if (s.Index < 16 && !arrived[s.Index]) { arrived[s.Index] = true; client.SendControllerArrival(s.Index); }
                        client.SendGamepad(Touchpad(s), padMask);
                    }
                }, (i, added) => { if (added) fx.PlayerNumber(i); }) { MicButtonChanged = down => StreamLink.Mic(down), BackPaddles = BackPaddles.Read }; // a voice party's mute
                Log?.Invoke($"Controller: {backend.Name}, {ctl.Summary}");
            }
            catch (Exception ex) { Log?.Invoke("No controller (" + ex.Message + "): keyboard and mouse only."); }

        if (overlay is not null)
            overlay.SettingsChanged += change =>
            {
                var next = change(AppSettings.Load());
                try { next.Save(); } catch (IOException) { }
                live = next;
                overlay.Sync(next);
                if (window is not null)
                {
                    window.Scaling = next.Scaling; window.Sharpen = (int)next.Clarity; window.Enhance = next.Enhance;
                    window.ColorFilter = next.ColorFilter; window.ColorFilterStrength = next.ColorFilterStrength;
                    window.HdrBoost = next.HdrBoost;
                }
                if (audio is not null) audio.Volume = next.Audio ? Math.Clamp(next.Volume, 0, 100) / 100f : 0;
            };

        client.Frame += (f, now) =>
        {
            // Timestamps from arrival (90 kHz), so pacing doesn't depend on how the host counts.
            uint ts = (uint)(now * 90);
            buffer.Enqueue(new AccessUnit(f.Data, ts, f.Keyframe, now), ts, now);
            Interlocked.Increment(ref _frames);
            video?.Notify();
        };
        client.Audio += (opus, seq) => { audio?.Push(opus, seq); replay?.AddAudio(opus); };
        client.CodecChosen += codec =>
        {
            if (codec == VideoCodec.H264 || video is null || window is null) return;
            var d3d = window.D3D11Device;
            video.SwitchDecoder(() => VideoDecoder.Create(o.HardwareDecode, d3d, codec));
        };
        client.HdrModeChanged += on => { if (window is not null) window.HdrContent = on; };
        client.Rumble += (pad, low, high) =>
        {
            float k = Math.Clamp(live.RumbleStrength, 0, 100) / 100f;
            backend?.Rumble(pad, low * k, high * k, 0, 0, low + high > 0 ? 10_000 : 0);
        };
        client.TriggerRumble += (pad, l, r) =>
        {
            float k = Math.Clamp(live.RumbleStrength, 0, 100) / 100f;
            if (ds?.ImpulseTriggers(pad, l * k, r * k) == true) return; // a DualSense: its adaptive triggers vibrate
            if (!live.TriggerRumble) return;
            backend?.Rumble(pad, 0, 0, l * k, r * k, l + r > 0 ? 10_000 : 0);
        };
        client.Ended += why =>
        {
            ended = why;
            overlay?.ShowToast(why, 4000, ToastKind.Warn);
            _ = Task.Delay(3000).ContinueWith(_ => Stop());
        };

        // Max: the stream is this screen's size (read on this thread: SDL wants its window calls here).
        var display = window?.DisplayPixels();
        // HDR: asked for when this screen can show it and the decoder can do HEVC (the PC may still say no).
        bool hdr = live.Hdr && window is { CanShowHdr: true, DisplayIsHdr: true } && VideoDecoder.CanDecodeHevc;
        if (live.Hdr && window is not null) Log?.Invoke(hdr ? "HDR: this screen can show it; asking the PC" : "HDR: off (this screen isn't in HDR mode, or this renderer can't show it)");
        if (display is { } dp) Log?.Invoke($"Display {dp.Width}x{dp.Height} @ {dp.Hz} Hz; asking the PC for {LaunchFor(live, display).Width}x{LaunchFor(live, display).Height}");
        // Connect off the main thread (the window keeps drawing meanwhile).
        overlay?.SetGuestStatus($"Starting {title} on {pcName}", "Connecting to the PC. This usually takes a few seconds.");
        SetStage(PlayerStage.Connecting, $"Starting {title} on {pcName}");
        video?.Start();
        var connect = Task.Run(async () =>
        {
            try
            {
                await client.StartAsync(api, o.AppId, LaunchFor(live, display) with { Hdr = hdr }, quitOther: o.QuitOther);
                overlay?.SetGuestStatus(null);
                SetStage(window is null ? PlayerStage.Streaming : PlayerStage.StartingVideo, window is null ? $"Connected to {pcName} (no picture)" : "Starting the picture");
                pump?.Start();
                if (o.Seconds > 0) _ = Task.Delay(TimeSpan.FromSeconds(o.Seconds)).ContinueWith(_ => Stop());
            }
            catch (Exception ex)
            {
                failed = true;
                ended = Friendly(ex, pcName);
                Log?.Invoke("Couldn't start: " + ex.Message);
                Stop();
            }
        });

        double lastStats = 0;
        void EverySecond()
        {
            if (!client.Running) return;
            var s = client.TakeStats();
            ClientStats?.Invoke(s);
            var l = new LiveStats
            {
                TimeS = client.NowMs / 1000, Mbps = s.Kbps / 1000, PingMs = s.ControlRttMs, Link = "Connected",
                LossPct = s.VideoPackets > 0 ? 100.0 * s.FramesLost / Math.Max(1, s.FramesOut + s.FramesLost) : 0,
                Verdict = $"{pcName} · {s.Recovered} lost packets rebuilt · {s.FramesLost} frames lost",
                Pads = pump?.Stats().PadsConnected ?? 0,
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
            if (video?.TakeDecodeError() == true) client.RequestKeyframe();
            if (replay?.ShouldAskKeyframe() == true) client.RequestKeyframe();
            Stats?.Invoke(l);
        }

        if (window is not null)
        {
            window.Run(() =>
            {
                Interlocked.Increment(ref _ticks); InMainLoop = true;
                overlay?.Apply(window);
                if (overlay is not null) ds?.Pause(overlay.HoldsInput);
                if (client.NowMs - lastStats >= 1000) { lastStats = client.NowMs; EverySecond(); }
                return !_stop.IsSet;
            });
            if (window.QuitRequested) Stop();
        }
        else
            while (!_stop.Wait(50))
            {
                Interlocked.Increment(ref _ticks); InMainLoop = true;
                if (client.NowMs - lastStats >= 1000) { lastStats = client.NowMs; EverySecond(); }
            }
        InMainLoop = false;

        window?.Hide(); // off the screen at once: Vexel comes back while it shuts down
        SetStage(PlayerStage.Stopping, "Leaving");
        connect.Wait(TimeSpan.FromSeconds(5));
        client.Stop();
        ds?.Reset();
        pump?.Dispose();
        video?.Dispose();
        audio?.Dispose();
        LastWindow = window?.WindowedRect is { } r ? new WindowPlace(r.X, r.Y, r.W, r.H) : null;
        window?.Dispose();
        if (failed) { SetStage(PlayerStage.Failed, ended ?? "Couldn't start the stream"); return 1; }
        SetStage(PlayerStage.Ended, ended ?? $"Left {title} (it's still running on {pcName})");
        return 0;
    }

    /// <summary>A start failure in words for the connecting screen.</summary>
    public static string Friendly(Exception ex, string pcName) => ex switch
    {
        GameStreamException { Status: 401 } => $"{pcName} doesn't know this device any more. Pair again from the PCs page.",
        GameStreamException g => g.Message,
        TimeoutException => $"{pcName} didn't answer. Is it on, with Sunshine running, on this network?",
        HttpRequestException h when h.InnerException is System.Security.Authentication.AuthenticationException =>
            $"{pcName} answered with a different certificate. Pair again if Sunshine was reinstalled.",
        HttpRequestException or System.Net.Sockets.SocketException => $"Couldn't reach {pcName}. Is it on, with Sunshine running, on this network?",
        _ => ex.Message,
    };
}

/// <summary>
/// Keys and mouse for the PC: Windows virtual-key codes with the modifiers held, mouse movement, the wheel, and
/// button presses worked out from the held-buttons state the window reports.
/// </summary>
internal sealed class PcKeys(PcStreamClient client)
{
    private byte _mods;
    private InputPacket.MouseButtons _buttons;

    public void Send(IReadOnlyList<(byte Vk, bool Down)> keys)
    {
        foreach (var (vk, down) in keys)
        {
            byte bit = vk switch
            {
                0x10 or 0xA0 or 0xA1 => PcInput.ModShift,
                0x11 or 0xA2 or 0xA3 => PcInput.ModCtrl,
                0x12 or 0xA4 or 0xA5 => PcInput.ModAlt,
                0x5B or 0x5C => PcInput.ModMeta,
                _ => 0,
            };
            if (bit != 0) _mods = down ? (byte)(_mods | bit) : (byte)(_mods & ~bit);
            client.SendKey(vk, down, _mods);
        }
    }

    public void Mouse(int dx, int dy, int wheelX, int wheelY, InputPacket.MouseButtons held)
    {
        client.SendMouseMove(dx, dy);
        if (wheelY != 0) client.SendWheel(wheelY);
        var changed = held ^ _buttons;
        _buttons = held;
        foreach (var (b, code) in new[]
        {
            (InputPacket.MouseButtons.Left, PcInput.ButtonLeft), (InputPacket.MouseButtons.Right, PcInput.ButtonRight),
            (InputPacket.MouseButtons.Middle, PcInput.ButtonMiddle), (InputPacket.MouseButtons.X1, PcInput.ButtonX1),
            (InputPacket.MouseButtons.X2, PcInput.ButtonX2),
        })
            if ((changed & b) != 0) client.SendMouseButton(code, (held & b) != 0);
    }
}
