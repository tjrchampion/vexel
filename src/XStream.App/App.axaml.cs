using Avalonia.VisualTree;
using XStream.Player;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using XStream.App.Services;
using XStream.App.ViewModels;
using XStream.App.Views;

namespace XStream.App;

public partial class App : Application
{
    private XboxService? _xbox;
    private GamepadNavigator? _pad;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            MacDockIcon.Apply();
            if (NativeBundle.IsReady) StartMain(desktop);
            else ShowSetup(desktop);
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>First launch of this version (single-file Windows build): unpack SDL2/FFmpeg with a progress window.</summary>
    private void ShowSetup(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var splash = new SplashWindow();
        desktop.MainWindow = splash;
        splash.Opened += async (_, _) =>
        {
            var progress = new Progress<(double fraction, string what)>(p => splash.Report(p.fraction, p.what));
            try { await Task.Run(() => NativeBundle.EnsureExtracted(progress)); }
            catch (Exception ex)
            {
                splash.ShowError($"Couldn't unpack the video and controller libraries to {NativeBundle.Location}: {ex.Message} " +
                                 "Check there's about 120 MB free, then open Vexel again.");
                return;
            }
            var main = StartMain(desktop); // becomes the main window before the splash closes, so the app keeps running
            main.Show();
            splash.Close();
        };
    }

    private Window StartMain(IClassicDesktopStyleApplicationLifetime desktop)
    {
        {
            _xbox = new XboxService();
            var settings = new SettingsStore();
            Theme.Apply(settings.Current.ThemeAccent, settings.Current.ThemeBackground); // before any window is drawn
            Theme.SetCouchBackground(Environment.GetEnvironmentVariable("XSTREAM_DEMO_AMBIENT") ?? settings.Current.CouchBackground);
            var launcher = new StreamLauncher();
            var vm = new MainViewModel(_xbox, settings, launcher);
            var window = new MainWindow { DataContext = vm };
            desktop.MainWindow = window;
            // Couch mode: --couch, the setting, or started from Steam Big Picture / Game Mode (see CouchMode.Decide).
            vm.Couch.Enter(XStream.Core.Native.CouchMode.Decide(desktop.Args ?? [], false, true));
            // Full screen when the setting says so, and always in couch mode.
            bool? chosenFull = null; // Full screen / Use a window, pressed since it started
            bool WantFull() => chosenFull ?? (settings.Current.LauncherFullscreen || vm.Couch.Reason != XStream.Core.Native.CouchStart.Off);

            // Controller navigation (paused while streaming: the stream reads the pad itself).
            _pad = new GamepadNavigator(window);
            _pad.Back += vm.Back;
            // The screensaver: Vexel in front, nothing playing, nobody there.
            var idle = new IdleWatch(window,
                () => settings.Current.Screensaver == "off" ? null : TimeSpan.FromMinutes(Math.Clamp(settings.Current.ScreensaverMinutes, 1, 120)),
                () => window.IsActive && window.WindowState != WindowState.Minimized && !vm.Stream.IsRunning && !vm.Accounts.IsFirstRun && vm.ShellEnabled && !vm.Party.MicButton.Choosing && GamepadNavigator.Hold?.Invoke() != true);
            _pad.Watch = idle.Pad;
            idle.Changed += on => { if (on) window.Saver.Start(settings.Current.Screensaver, vm.Home.Pictures()); else window.Saver.Stop(); };
            vm.SettingsPage.PreviewScreensaver = () => DispatcherTimer.RunOnce(idle.Start, TimeSpan.FromMilliseconds(400));
            if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SAVER") is { Length: > 0 } saver) DispatcherTimer.RunOnce(() => window.Saver.Start(saver, vm.Home.Pictures()), TimeSpan.FromSeconds(3));
            // Navigation sounds (Settings): the controller's moves make theirs in the navigator; panels, here as they open.
            void ApplySounds(XStream.Core.Config.AppSettings s)
            {
                XStream.Core.Audio.UiSounds.Enabled = s.UiSounds;
                XStream.Core.Audio.UiSounds.Volume = Math.Clamp(s.UiSoundVolume / 100, 0, 1);
            }
            XStream.Core.Audio.UiSounds.Log = StreamLauncher.Trace;
            XStream.Core.Handheld.AllyHid.Log = StreamLauncher.Trace;
            ApplySounds(settings.Current);
            settings.Changed += ApplySounds;
            string? demoSize = Environment.GetEnvironmentVariable("XSTREAM_DEMO_UISIZE");
            UiSize.Set(demoSize ?? settings.Current.UiSize, demoSize ?? settings.Current.UiSizeTv);
            settings.Changed += s => UiSize.Set(s.UiSize, s.UiSizeTv);
            // A handheld: its own screen, or the TV it's plugged into? Looked at again whenever the screens or the window change.
            void LookAtScreen()
            {
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SCREEN") is { Length: > 0 } ds && Enum.TryParse<UiScreen>(ds, true, out var fake)) { UiSize.On(fake); return; }
                if (XStream.Core.Handheld.HandheldDevice.Current is null && !XStream.Core.Native.SteamDeck.IsDeckOrGameMode) return;
                var on = window.Screens.ScreenFromWindow(window);
                bool? own = XStream.Core.Native.ScreenKind.IsBuiltIn(window.TryGetPlatformHandle()?.Handle ?? 0, on?.DisplayName);
                // Can't tell: no handheld's own screen is as big as a 4K TV.
                UiSize.On(own ?? Math.Max(on?.Bounds.Width ?? 0, on?.Bounds.Height ?? 0) <= 2600 ? UiScreen.Handheld : UiScreen.Tv);
            }
            void LookSoon() => DispatcherTimer.RunOnce(LookAtScreen, TimeSpan.FromMilliseconds(400));
            window.Opened += (_, _) => { LookAtScreen(); LookSoon(); };
            window.Screens.Changed += (_, _) => LookSoon();
            window.PositionChanged += (_, _) => LookSoon();
            window.Resized += (_, _) => LookSoon();
            bool panelWas = false;
            void PanelSound()
            {
                bool open = vm.Couch.HasOverlay || vm.QuickMenu.IsOpen || vm.Store.Modal;
                if (open && !panelWas && _pad.Connected > 0) XStream.Core.Audio.UiSounds.Play(XStream.Core.Audio.UiSound.Open);
                panelWas = open;
            }
            vm.Couch.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CouchViewModel.HasOverlay)) PanelSound(); };
            vm.QuickMenu.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(QuickMenuViewModel.IsOpen)) PanelSound(); };
            vm.Store.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StoreViewModel.Modal)) PanelSound(); };
            _pad.ConnectedChanged += () => { vm.ControllerKind = _pad.Kind; vm.Controllers = _pad.Connected; };
            _pad.SwitchPage += vm.SwitchPage;
            _pad.Start += () =>
            {
                // Browsing Vexel while a game plays in the mini player: Menu goes back to the game.
                if (vm.Stream.IsBrowsing && !vm.SwitchPrompt.IsOpen) { vm.Stream.ReturnToGameCommand.Execute(null); return; }
                if (!vm.ShellEnabled) return;
                vm.Couch.ToggleMenu();
            };
            // X: a tile's options; in couch search, delete a letter.
            _pad.Options += item =>
            {
                if (vm.Couch.Typing) vm.Couch.Backspace();
                else if (vm.Couch.ShowCouch && vm.Couch.IsStoreTab && !vm.Couch.HasOverlay) { if (vm.Store.PanelOpen) vm.Store.ClosePanel(); else vm.Store.OpenPanel(); } // the store's genres and filters
                else vm.Couch.ShowOptions(item);
            };
            vm.Couch.FocusRequested += _pad.FocusDefaultSoon;
            _pad.Step += vm.Step;
            vm.Couch.IsFullScreen = () => window.WindowState == WindowState.FullScreen;
            vm.Couch.ToggleFullScreen = () => window.ToggleFullscreen?.Invoke();
            vm.Store.PropertyChanged += (_, e) =>
            {
                // A game's prices opened or closed, or a new category: the controller lands in it.
                if (e.PropertyName is nameof(StoreViewModel.DetailOpen) or nameof(StoreViewModel.Category) or nameof(StoreViewModel.PanelOpen)) _pad.FocusDefaultSoon();
            };
            _pad.Refresh += () =>
            {
                // Y in couch mode: search (a space while typing). Refresh is in its menu.
                if (vm.Couch.Typing) { vm.Couch.Space(); return; }
                if (vm.Couch.ShowCouch) { if (!vm.Couch.HasOverlay) vm.Couch.OpenSearch(); return; }
                if (vm.IsSignedIn && vm.CurrentPage == vm.Consoles) vm.Consoles.RefreshCommand.Execute(null);
                else if (vm.IsSignedIn && vm.CurrentPage == vm.Friends) vm.Friends.RefreshCommand.Execute(null);
                else if (vm.CurrentPage == vm.SettingsPage) { vm.SettingsPage.Section = "System"; vm.SettingsPage.RunChecksCommand.Execute(null); }
            };
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(MainViewModel.IsSignedIn) or nameof(MainViewModel.CurrentPage)) _pad.FocusDefaultSoon();
            };
            // The phone sign-in and the first-run step: focus their main button (and the page again when they close).
            vm.PhoneSignIn.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(PhoneSignInViewModel.State) or nameof(PhoneSignInViewModel.IsOpen)) _pad.FocusDefaultSoon();
            };
            vm.Accounts.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AccountsViewModel.IsFirstRun)) _pad.FocusDefaultSoon(); };
            vm.SwitchPrompt.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SwitchPromptViewModel.IsOpen)) _pad.FocusDefaultSoon(); };
            vm.AddApp.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AddAppViewModel.IsOpen)) _pad.FocusDefaultSoon(); };
            // Quick settings (brightness, power limit per game): the Xbox button, both sticks in, or a ROG Ally's own buttons
            // open it, from behind a game too (Vexel comes forward over it). While a game is in front, the rest of the
            // controller is the game's: Vexel ignores it.
            // The ROG Ally's controller mode on Auto: a gamepad while Vexel is in front (its menus need one) or a game plays.
            vm.Power.VexelInFront = () => window.IsActive;
            window.Activated += (_, _) => _ = vm.Power.UpdateController();
            window.Deactivated += (_, _) => _ = vm.Power.UpdateController();
            vm.Power.Start();
            vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.AskStartup)) _pad.FocusDefaultSoon(); };
            // First run on a handheld: offer to start with it (after the window's up; never in demos and screenshots).
            if (!Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal)))
                DispatcherTimer.RunOnce(vm.MaybeAskStartup, TimeSpan.FromSeconds(2));
            else if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_STARTUP") == "1") DispatcherTimer.RunOnce(() => vm.AskStartup = true, TimeSpan.FromSeconds(2));
            // A gaming boost left over from a crash is put back (couch mode does this itself before boosting again).
            if (vm.Couch.Reason == XStream.Core.Native.CouchStart.Off) _ = XStream.Core.Boost.GameBoost.RestoreLeftoverAsync(StreamLauncher.Trace);
            vm.QuickMenu.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(QuickMenuViewModel.IsOpen) or nameof(QuickMenuViewModel.Tab)) _pad.FocusDefaultSoon(); };
            // The startup animation: the logo and its sound (not in demos and screenshots, unless asked for).
            var intro = window.FindControl<BootIntroView>("Intro")!;
            bool demo = Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("XSTREAM_DEMO_", StringComparison.Ordinal));
            if (settings.Current.BootIntro && (!demo || Environment.GetEnvironmentVariable("XSTREAM_DEMO_INTRO") is not null))
            {
                intro.IsVisible = true; // covers the window from its first frame
                window.Opened += (_, _) =>
                {
                    if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_INTRO") is { } at && double.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, out double secs))
                        intro.Frame(secs); // a still of one moment, for screenshots
                    else intro.Run(sound: true);
                };
                intro.Finished += _pad.FocusDefaultSoon;
            }
            _pad.Background = () =>
            {
                // During the animation the controller only skips it.
                if (intro.IsVisible) { if (GamepadNavigator.Latest is { } st && st.Buttons != default) intro.Skip(); return true; }
                if (window.IsActive || vm.QuickMenu.IsOpen) return false;
                return vm.Power.Active?.Local is not null || (OperatingSystem.IsWindows() && !XStream.Core.Handheld.AppSwitcher.VexelInFront());
            };
            Action? updatePad = null;
            bool overStream = false; // ...or over a stream
            OverlayWindow? overlay = null; // quick settings over a game (below)
            // The MSI Claw's buttons need the helper: Windows asks once each time Vexel starts, while they're turned on.
            if (settings.Current.HandheldButtonMenu && XStream.Core.Handheld.HandheldButtons.NeedsHelper && !demo)
                DispatcherTimer.RunOnce(() => _ = XStream.Core.Handheld.ElevatedHelper.StartAsync(), TimeSpan.FromSeconds(4));
            _pad.HandheldButtonsOn = () => settings.Current.HandheldButtonMenu;
            void MakerAppAway() => XStream.Core.Handheld.HandheldButtons.SendMakerAppAway(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                // Back on top of Armoury Crate: the overlay over a game, or Vexel's window.
                if (vm.QuickMenu.InOverlay && overlay is not null)
                {
                    if (overStream || settings.Current.OverlayKeepsGameInFront) WindowFront.MakeOverlay(overlay, noActivate: true);
                    else WindowFront.Bring(overlay);
                }
                else WindowFront.Bring(window);
            }));
            _pad.HandheldButton += MakerAppAway;
            // The button's setup is waiting for a press: that's its test, not a request for the menu.
            _pad.ButtonTest = press =>
            {
                if (!vm.QuickMenu.ButtonSetup.TakePress(press)) return false;
                if (press == XStream.Core.Handheld.ButtonPress.Short) MakerAppAway();
                return true;
            };
            // Armoury Crate's services paused for a button that's since been given back (changed in Settings, or a crash
            // part-way): start them again as they were.
            if (!settings.Current.HandheldButtonMenu && XStream.Core.Handheld.MakerServices.Paused && !demo)
                DispatcherTimer.RunOnce(() => _ = XStream.Core.Handheld.MakerServices.RestoreAsync(StreamLauncher.Trace), TimeSpan.FromSeconds(5));
            // Typing a Wi-Fi password: the system's keyboard types into the window in front, so the menu takes it (the game gets
            // it back when the menu closes), and while that keyboard's up the controller is its own, not the menu's.
            vm.QuickMenu.Wifi.GamepadsHere = () => _pad.Connected > 0;
            bool keyboardUp = false;
            vm.QuickMenu.Wifi.TypingStarted += () =>
            {
                if (!vm.QuickMenu.InOverlay || overlay is null) return;
                WindowFront.MakeOverlay(overlay, noActivate: false);
                WindowFront.Bring(overlay);
            };
            if (OperatingSystem.IsWindows())
            {
                var keyboardTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                keyboardTimer.Tick += (_, _) => keyboardUp = XStream.Core.Handheld.Shortcuts.KeyboardUp();
                vm.QuickMenu.Wifi.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(WifiViewModel.Typing)) return;
                    keyboardTimer.IsEnabled = vm.QuickMenu.Wifi.Typing;
                    if (!vm.QuickMenu.Wifi.Typing) keyboardUp = false;
                };
                var heldBefore = GamepadNavigator.Hold;
                GamepadNavigator.Hold = () => keyboardUp || heldBefore?.Invoke() == true;
            }
            // Over a game running on this computer, quick settings opens in an overlay of its own (a see-through,
            // always-on-top window: nothing goes into the game, so anti-cheat isn't involved) instead of bringing
            // Vexel's window over the game, which knocked full-screen games out of full screen.
            // Over a stream too: the stream lets go of the controller while the menu is up, and gets it back when it closes.
            void MenuOverStream()
            {
                if (vm.QuickMenu.IsOpen) { vm.QuickMenu.Close(); return; }
                if (!vm.Stream.IsStreaming) { launcher.Tell("hold off"); return; }
                launcher.Tell("hold on");
                overlay ??= new OverlayWindow { DataContext = vm.QuickMenu };
                overStream = true;
                vm.QuickMenu.InOverlay = true;
                vm.QuickMenu.Open();
                overlay.ShowOverGame(window, keepGameInFront: true);
                _pad.Target = overlay;
                _pad.Enable();
            }
            launcher.MenuRequested += () => Dispatcher.UIThread.Post(MenuOverStream);
            vm.Stream.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(StreamViewModel.IsStreaming)) return;
                if (vm.Stream.IsStreaming) launcher.Tell(OverlayWindow.Supported ? "vexel-menu on" : "vexel-menu off");
                else if (overStream) vm.QuickMenu.Close();
            };
            desktop.Exit += (_, _) => vm.Remap.Dispose();
            StatsWindow.Run(window, vm.Power, () => vm.QuickMenu.IsOpen);
            vm.QuickMenu.StreamCommand = c => { vm.QuickMenu.Close(); launcher.Tell(c); };
            // A page, the party or the notifications, from the menu over a game or stream: Vexel comes forward on it.
            vm.QuickMenu.GoTo = where =>
            {
                bool stream = vm.Stream.IsStreaming && !vm.Stream.IsAway;
                vm.QuickMenu.Close();
                void Go()
                {
                    if (where == "Party") { if (!vm.Couch.PartyOpen) vm.Couch.ToggleParty(); }
                    else if (where == "Notifications") { if (!vm.Couch.NotificationsOpen) vm.Couch.ToggleNotifications(); }
                    else vm.Go(where);
                    _pad.FocusDefaultSoon();
                }
                if (!stream) { WindowFront.Bring(window); Go(); return; }
                void Away(object? s, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName != nameof(StreamViewModel.IsAway)) return;
                    vm.Stream.PropertyChanged -= Away;
                    if (vm.Stream.IsAway) Dispatcher.UIThread.Post(Go);
                }
                vm.Stream.PropertyChanged += Away;
                if (!launcher.Tell("browse")) vm.Stream.PropertyChanged -= Away;
            };
            _pad.QuickMenu += () =>
            {
                if (vm.QuickMenu.IsOpen) { vm.QuickMenu.Close(); return; }
                if (vm.Stream.IsStreaming && !vm.Stream.IsAway)
                {
                    if (OverlayWindow.Supported) MenuOverStream(); else launcher.Tell("own-menu");
                    return;
                }
                if (OverlayWindow.Supported && !window.IsActive && vm.Power.Active?.Local is not null)
                {
                    overlay ??= new OverlayWindow { DataContext = vm.QuickMenu };
                    vm.QuickMenu.InOverlay = true;
                    vm.QuickMenu.Open();
                    overlay.ShowOverGame(window, settings.Current.OverlayKeepsGameInFront);
                    _pad.Target = overlay;
                    return;
                }
                if (!window.IsActive || !window.IsVisible) WindowFront.Bring(window);
                vm.QuickMenu.Open();
            };
            vm.QuickMenu.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(QuickMenuViewModel.IsOpen) || vm.QuickMenu.IsOpen || !vm.QuickMenu.InOverlay) return;
                overlay?.HideOverGame(giveBack: !overStream);
                vm.QuickMenu.InOverlay = false;
                _pad.Target = window;
                if (overStream) { overStream = false; launcher.Tell("hold off"); updatePad?.Invoke(); }
            };
            vm.QuickMenu.ReturnToGame = game =>
            {
                if (game.Local is null) { if (vm.Stream.IsBrowsing) vm.Stream.ReturnToGameCommand.Execute(null); return; }
                // Where Vexel can't hand the front to the game (Linux), it steps aside instead.
                if (!WindowFront.Game(game.Local.ProcessId, game.Local.Program)) window.WindowState = WindowState.Minimized;
            };
            vm.QuickMenu.StepAside = () => window.WindowState = WindowState.Minimized;
            // Back in Vexel (perhaps from installing something in a store): look for newly installed games.
            long lastScan = Environment.TickCount64;
            window.Activated += (_, _) =>
            {
                if (Environment.TickCount64 - lastScan < 15_000) return;
                lastScan = Environment.TickCount64;
                vm.LocalHome.Refresh();
            };
            // Is the Xbox button Vexel's just now? Always in Vexel and its streams; outside, as chosen in Settings.
            bool InVexel() => window.IsActive || vm.QuickMenu.IsOpen
                || (OperatingSystem.IsWindows() ? XStream.Core.Handheld.AppSwitcher.VexelInFront() : vm.Stream.IsStreaming && !vm.Stream.IsAway);
            bool Ours() => settings.Current.OutsideButton != "system" || InVexel();
            _pad.StreamHasPad = () => settings.Current.ControllerNavigation && vm.Stream.IsStreaming && !vm.Stream.IsAway;
            _pad.SystemHasButtons = () => !Ours();
            if (OperatingSystem.IsWindows() && !demo)
            {
                // Game Bar's own switch follows, so a press never opens both; Vexel's closing puts it back as it was.
                XStream.Core.Handheld.GameBarButton.Restore(); // after a crash
                void GameBar()
                {
                    if (!settings.Current.ControllerNavigation) XStream.Core.Handheld.GameBarButton.Restore();
                    else XStream.Core.Handheld.GameBarButton.Set(!Ours(), StreamLauncher.Trace);
                }
                var gameBarTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => GameBar());
                gameBarTimer.Start();
                desktop.Exit += (_, _) => { gameBarTimer.Stop(); XStream.Core.Handheld.GameBarButton.Restore(); };
            }
            // A held Xbox or Armoury Crate button is the system's app switcher: Vexel stays out of its way (and if the
            // press had just opened quick settings, it's closed again). If the system hasn't answered a moment later,
            // Vexel opens the switcher itself (Windows versions, and Game Bar's switch being off, differ in whether they do).
            _pad.LongPress += () =>
            {
                XStream.Core.Handheld.HandheldButtons.StopSendingAway();
                if (vm.QuickMenu.IsOpen && Environment.TickCount64 - vm.QuickMenu.OpenedAt < 2000) vm.QuickMenu.Close();
                bool active = window.IsActive;
                DispatcherTimer.RunOnce(async () =>
                {
                    if (OperatingSystem.IsWindows() ? XStream.Core.Handheld.AppSwitcher.Showing() : !active || !window.IsActive)
                    {
                        StreamLauncher.Trace("Button held: the system answered");
                        return;
                    }
                    if (vm.QuickMenu.InOverlay) vm.QuickMenu.Close();
                    if (OperatingSystem.IsWindows()) await Task.Delay(120); // the overlay gone, and the front handed on
                    var front = XStream.Core.Handheld.AppSwitcher.Front();
                    bool ok = await Task.Run(XStream.Core.Handheld.AppSwitcher.Open);
                    if (ok && OperatingSystem.IsWindows())
                    {
                        await Task.Delay(700);
                        ok = XStream.Core.Handheld.AppSwitcher.Showing() || XStream.Core.Handheld.AppSwitcher.Front() != front;
                    }
                    StreamLauncher.Trace("Button held: " + (ok ? "opened the app switcher" : "no app switcher here"));
                    // Vexel instead of the desktop has no switcher of Windows': Vexel's own menu lists what's open.
                    if (!ok && OperatingSystem.IsWindows() && !vm.QuickMenu.IsOpen && !vm.Stream.IsStreaming) { WindowFront.Bring(window); vm.QuickMenu.Open(); }
                }, TimeSpan.FromMilliseconds(600));
            };
            vm.QuickMenu.BeforePowerOff = () => { vm.Couch.EndBoostNow(); vm.Power.LeavingVexel(); if (vm.Stream.IsRunning) launcher.Stop(); };
            vm.QuickMenu.QuitVexel = () => vm.ExitCommand.Execute(null);
            vm.QuickMenu.SwitchTo = r =>
            {
                if (WindowFront.Game(r.ProcessId, r.Program)) return;
                // No window to bring forward (an app in the tray): starting it again brings it up; a game Vexel can't
                // reach (Linux): Vexel steps aside.
                if (r.Game.Id.StartsWith("added:", StringComparison.Ordinal)) XStream.Core.Local.InstalledGames.Start(r.Game.Launch);
                else window.WindowState = WindowState.Minimized;
            };
            // A stream is a game too: its profile applies while it plays.
            vm.Stream.RunningChanged += running =>
            {
                if (!running) { vm.Power.SetStream(null, null); return; }
                string game = vm.Stream.StartingGame, console = vm.Stream.ConsoleName;
                if (game.Length > 0) vm.Power.SetStream("stream:" + game, game);
                else vm.Power.SetStream("stream:" + console, $"Streaming from {console}");
            };
            // "Brightness & power" in the stream's menu: browse Vexel with the quick menu open.
            // A voice party's microphone follows the mute key and button in a stream, and says so over the game.
            launcher.MicKey += k => Dispatcher.UIThread.Post(() => vm.Party.MicKey(k));
            vm.Party.Notices += (name, text) => { if (vm.Stream.IsRunning) launcher.Notice(name, text); else vm.Consoles.Say(text); };
            // Notifications over what you're playing: the stream draws its own; over a game on this computer, a small window
            // of Vexel's, always on top (as quick settings does; not on a Mac or in Steam's Game Mode).
            ToastWindow? toast = null;
            vm.Notifications.ShowOverGame = n =>
            {
                if (vm.Stream.IsRunning && !vm.Stream.IsAway && !vm.Stream.ShowStartScreen) return launcher.Notice(n.Title, n.Detail);
                if (window.IsActive || vm.Power.Active?.Local is null || !OverlayWindow.Supported) return false;
                (toast ??= new ToastWindow()).ShowOverGame(window, n);
                return true;
            };
            launcher.QuickMenuRequested += () => Dispatcher.UIThread.Post(() =>
            {
                vm.Stream.IsBrowsing = true;
                vm.Stream.IsAway = true;
                vm.QuickMenu.Open();
            });

            // Browsing Vexel with the game in the floating mini player (bottom right): moving right or down past the last
            // thing on screen puts the focus on the mini player itself (it lights up); A zooms back into the game, and
            // left, up or B come back to where you were.
            bool pipFocus = false;
            Control? beforePip = null;
            void Pip(bool on)
            {
                if (pipFocus == on) return;
                pipFocus = on;
                vm.Stream.PipFocus(on);
                if (on) { beforePip = _pad.Focused; window.FocusManager?.ClearFocus(); }
                else if (beforePip is { IsEffectivelyVisible: true } b) b.Focus(Avalonia.Input.NavigationMethod.Directional);
                else _pad.FocusDefaultSoon();
            }
            _pad.EdgeReached = (dx, dy) =>
            {
                if (!vm.Stream.IsBrowsing || vm.SwitchPrompt.IsOpen || (dx <= 0 && dy <= 0)) return false;
                Pip(true);
                return true;
            };
            _pad.Intercept = b =>
            {
                if (!pipFocus) return false;
                if (!vm.Stream.IsBrowsing) { pipFocus = false; return false; }
                if (b.HasFlag(XStream.Core.Xbox.GamepadButtons.A)) { pipFocus = false; vm.Stream.ReturnToGameCommand.Execute(null); }
                else if ((b & (XStream.Core.Xbox.GamepadButtons.DPadLeft | XStream.Core.Xbox.GamepadButtons.DPadUp | XStream.Core.Xbox.GamepadButtons.B)) != 0) Pip(false);
                else if (b.HasFlag(XStream.Core.Xbox.GamepadButtons.Menu)) { pipFocus = false; vm.Stream.ReturnToGameCommand.Execute(null); }
                return true;
            };
            vm.Stream.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(StreamViewModel.IsBrowsing) && !vm.Stream.IsBrowsing) pipFocus = false; };
            vm.Consoles.Consoles.CollectionChanged += (_, _) => _pad.FocusDefaultSoon();
            // The launcher uses the controller when no stream is running, or while its Settings are open over one.
            void UpdatePad()
            {
                // ...and on the connecting screen, so B cancels.
                if (overStream) { _pad.Enable(); return; }
                _pad.ListenOnly = false;
                if (settings.Current.ControllerNavigation && (!vm.Stream.IsRunning || vm.Stream.IsAway || vm.Stream.ShowStartScreen)) _pad.Enable();
                else if (!settings.Current.ControllerNavigation && !vm.Stream.IsRunning && vm.Party.InParty && vm.Party.MicButton.HasOne) { _pad.ListenOnly = true; _pad.Enable(); }
                else _pad.Disable();
                vm.SettingsPage.ControllerStatus = _pad.Available ? $"Controller: {_pad.BackendName}" : "No controller library found";
            }
            updatePad = UpdatePad;
            // A voice party's microphone button, in Vexel and over a game (a stream watches it itself, and says so).
            _pad.Mic = () => vm.Party.InParty && !vm.Stream.IsStreaming ? vm.Party.MicButton.Trigger : XStream.Core.Input.MicTrigger.None;
            _pad.MicChanged += down => vm.Party.MicKey(down ? "down" : "up");
            _pad.AllyButtons = () => settings.Current.AllyBackButtons;
            vm.Party.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PartyViewModel.InParty)) UpdatePad(); };
            vm.Party.MicButton.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MicButtonViewModel.HasOne)) UpdatePad(); };
            if (settings.Current.AllyBackButtons && XStream.Core.Handheld.BackButtons.NeedsSetting && !demo)
            {
                _ = XStream.Core.Handheld.BackButtons.SetAllyAsync(true);
            }
            desktop.Exit += (_, _) => { if (settings.Current.AllyBackButtons && XStream.Core.Handheld.BackButtons.NeedsSetting && !demo) XStream.Core.Handheld.BackButtons.SetAllyAsync(false).Wait(2000); };
            // One window, not two: the stream opens over the launcher's own window (same place, size and display), the
            // launcher steps aside when the picture is up, and comes back where the stream's window was.
            // Screen units: Windows and Linux (X11) work in physical pixels in both processes (Windows: per-monitor DPI
            // aware); on macOS SDL works in points, i.e. Avalonia's desktop units.
            double ToSdl() => !OperatingSystem.IsMacOS() ? 1 : 1 / Math.Max(0.5, window.DesktopScaling);
            PixelPoint frameOffset = default; // client area's top-left minus the window's position (title bar, border)
            launcher.Placement = () =>
            {
                if (!window.IsVisible || window.WindowState == WindowState.Minimized) return null;
                var tl = window.PointToScreen(new Point(0, 0));
                var br = window.PointToScreen(new Point(window.ClientSize.Width, window.ClientSize.Height));
                frameOffset = new PixelPoint(tl.X - window.Position.X, tl.Y - window.Position.Y);
                double k = ToSdl();
                return new WindowPlace((int)Math.Round(tl.X * k), (int)Math.Round(tl.Y * k),
                    (int)Math.Round((br.X - tl.X) * k), (int)Math.Round((br.Y - tl.Y) * k));
            };
            WindowPlace? returnTo = null;
            launcher.WindowClosedAt += p => returnTo = p;
            void HideForStream()
            {
                if (!OperatingSystem.IsMacOS()) window.Hide(); // no second taskbar button next to the stream's
                else window.WindowState = WindowState.Minimized; // macOS: keep it in the Dock's window list
            }
            void ShowLauncher()
            {
                window.Show();
                window.SetFullScreen(WantFull());
                if (returnTo is { } p && window.WindowState == WindowState.Normal)
                {
                    double k = 1 / ToSdl();
                    window.Position = new PixelPoint((int)Math.Round(p.X * k) - frameOffset.X, (int)Math.Round(p.Y * k) - frameOffset.Y);
                    double toDip = !OperatingSystem.IsMacOS() ? 1 / window.RenderScaling : 1;
                    window.Width = p.W * toDip;
                    window.Height = p.H * toDip;
                }
                returnTo = null;
                window.Activate();
                // Back from hiding, Windows can leave the window unpainted (grey) until something changes: draw it now.
                window.InvalidateMeasure();
                window.InvalidateVisual();
                // Windows: if it still isn't allowed to the front (the stream's window was), lift it above the other
                // windows anyway. The mini player stays over it (always on top).
                if (OperatingSystem.IsWindows() && !window.IsActive) { window.Topmost = true; window.Topmost = false; }
            }
            bool fullscreenSetting = settings.Current.LauncherFullscreen;
            settings.Changed += s =>
            {
                UpdatePad();
                if (s.LauncherFullscreen != fullscreenSetting && window.WindowState != WindowState.Minimized)
                { chosenFull = s.LauncherFullscreen; window.SetFullScreen(s.LauncherFullscreen); }
                fullscreenSetting = s.LauncherFullscreen;
            };
            // The other of what's on screen now, whatever the setting says (they can differ: Big Picture, Game Mode).
            window.ToggleFullscreen = () =>
            {
                bool full = window.WindowState != WindowState.FullScreen;
                chosenFull = full;
                fullscreenSetting = full;
                window.SetFullScreen(full);
                settings.Update(s => s with { LauncherFullscreen = full });
            };

            // "More settings…" in the stream menu: show Settings over the stream; going back hands the controller back.
            vm.Stream.AwayChanged += () =>
            {
                UpdatePad();
                if (vm.Stream.IsAway)
                {
                    settings.Reload();
                    // "Browse Vexel": wherever you were (Home, or couch mode); "More settings…": Settings.
                    if (!vm.Stream.IsBrowsing) vm.SelectedNav = vm.Nav.First(n => n.Page == vm.SettingsPage);
                    ShowLauncher();
                    _pad.FocusDefaultSoon();
                }
                else if (vm.Stream.IsStreaming && settings.Current.HideLauncherWhileStreaming)
                    HideForStream();
            };

            // Exit: end a running stream cleanly (the console is told), then close.
            vm.ExitRequested += () =>
            {
                if (!vm.Stream.IsRunning) { desktop.Shutdown(); return; }
                launcher.Exited += _ => desktop.Shutdown();
                vm.Stream.StopCommand.Execute(null);
                DispatcherTimer.RunOnce(() => desktop.Shutdown(), TimeSpan.FromSeconds(8));
            };

            // The connecting screen is meant to fill the screen: on Windows go full screen for it if the
            // launcher is windowed and the stream will be full screen, and put the window back afterwards.
            bool tempFullscreen = false;
            vm.Stream.RunningChanged += running =>
            {
                if (running && OperatingSystem.IsWindows() && settings.Current.Fullscreen && window.WindowState == WindowState.Normal)
                {
                    tempFullscreen = true;
                    window.SetFullScreen(true);
                }
                else if (!running && tempFullscreen)
                {
                    tempFullscreen = false;
                    if (!WantFull()) window.SetFullScreen(false);
                }
            };
            vm.Stream.RunningChanged += running =>
            {
                UpdatePad();
                if (!settings.Current.HideLauncherWhileStreaming) return;
                // Hide behind the video once it's actually up; come back when the stream ends.
                if (!running) { settings.Reload(); ShowLauncher(); _pad.FocusDefaultSoon(); }
            };
            // The stream is ending: its window is already gone, so come back now, not when its process finishes closing.
            launcher.Leaving += () =>
            {
                if (!settings.Current.HideLauncherWhileStreaming || (window.IsVisible && window.WindowState != WindowState.Minimized)) return;
                ShowLauncher();
                _pad.FocusDefaultSoon();
            };
            vm.Stream.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(StreamViewModel.ShowLoader) or nameof(StreamViewModel.ShowStartScreen))
                {
                    UpdatePad();
                    _pad.FocusDefaultSoon();
                }
                if (e.PropertyName == nameof(StreamViewModel.IsStreaming) && vm.Stream.IsStreaming
                    && settings.Current.HideLauncherWhileStreaming)
                    HideForStream();
            };

            // Keep a warmed-up stream process ready so Stream starts quickly. It's recycled every 20 minutes
            // (fresh sign-in, live connection to the service) and replaced after each stream.
            void PrepareSoon(int ms) => DispatcherTimer.RunOnce(() => { if (vm.IsSignedIn && !vm.Stream.IsRunning) launcher.Prepare(); },
                TimeSpan.FromMilliseconds(ms));
            var recycle = new DispatcherTimer(TimeSpan.FromMinutes(20), DispatcherPriority.Background, (_, _) =>
            {
                if (!vm.IsSignedIn || vm.Stream.IsRunning) return;
                launcher.DropStandby();
                PrepareSoon(500);
            });
            recycle.Start();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(MainViewModel.IsSignedIn)) return;
                if (vm.IsSignedIn) PrepareSoon(1500); else launcher.DropStandby();
            };
            vm.Stream.RunningChanged += running => { if (!running) PrepareSoon(2500); };

            // Updates: clean up after the last one, check shortly after launch and every 6 hours.
            Updater.CleanUp();
            var updateTimer = new DispatcherTimer(TimeSpan.FromHours(6), DispatcherPriority.Background, async (_, _) => await vm.Updates.CheckAsync());
            updateTimer.Start();
            DispatcherTimer.RunOnce(() => _ = vm.Updates.CheckAsync(), TimeSpan.FromSeconds(3));
            vm.RestartRequested += async () =>
            {
                if (vm.Stream.IsRunning) return;
                launcher.DropStandby();
                vm.Updating = true;
                vm.UpdateNote = "Installing…";
                // Checking and copying it takes a moment: not on the window's own thread, so it can say so.
                bool done = await Task.Run(vm.Updates.ApplyAndRestart);
                if (done) { desktop.Shutdown(); return; }
                vm.Updating = false;
                vm.UpdateNote = vm.SettingsPage.UpdateStatus = vm.Updates.Status;
            };

            // Discord: "Playing <game> via Vexel" while the picture is up. What's running is looked up when the
            // stream starts and every 3 minutes (the game can change mid-stream).
            var discord = new DiscordPresence();
            string? shown = null;
            async Task UpdateDiscord()
            {
                var s = settings.Current;
                string appId = s.DiscordAppId is { Length: > 0 } id ? id : DiscordPresence.DefaultAppId;
                if (!vm.Stream.IsStreaming || !s.DiscordStatus || appId.Length == 0) { if (shown is not null) discord.Clear(); shown = null; return; }
                // A guest on a friend's stream: their game isn't on this account, so just whose stream it is.
                var now = vm.Stream.IsGuest ? null : await vm.Art.RefreshNowPlayingAsync(s);
                string game = vm.Stream.IsGuest ? "Playing together on " + vm.Stream.ConsoleName
                    : now?.Name is { Length: > 0 } g ? g : "Xbox remote play";
                int players = vm.Stream.TogetherPlayers;
                string liveOn = vm.Stream.LiveSite;
                string key = $"{game}|{players}|{liveOn}";
                if (!vm.Stream.IsStreaming || key == shown) return;
                bool sameGame = shown?.StartsWith(game + "|", StringComparison.Ordinal) == true;
                shown = key;
                // Play together: "Playing together (2 of 4)"; the clock keeps running when only the party changes.
                discord.Show(appId, game, liveOn.Length > 0 ? $"Live on {liveOn}" : players > 1 ? "Playing together" : $"Streaming from {vm.Stream.ConsoleName}",
                    now?.Art?.Url is { Length: > 0 } u ? XStream.Core.Xbox.XboxLibrary.Sized(u, 512) : null, now?.Name,
                    partySize: players > 1 ? players : 0, partyMax: 4, keepTime: sameGame);
            }
            var discordTimer = new DispatcherTimer(TimeSpan.FromMinutes(3), DispatcherPriority.Background, async (_, _) => await UpdateDiscord());
            discordTimer.Stop();
            vm.Stream.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(StreamViewModel.LiveSite)) { await UpdateDiscord(); return; }
                if (e.PropertyName != nameof(StreamViewModel.IsStreaming)) return;
                if (vm.Stream.IsStreaming) discordTimer.Start(); else discordTimer.Stop();
                await UpdateDiscord();
            };
            vm.Stream.TogetherPlayersChanged += async _ => await UpdateDiscord();
            desktop.Exit += (_, _) => discord.Dispose();

            window.Closing += (_, _) => { if (vm.Stream.IsRunning) launcher.Stop(); };
            desktop.Exit += (_, _) =>
            {
                vm.Couch.EndBoostNow();
                vm.Power.LeavingVexel();
                // Instead of the Windows desktop: quitting opens the desktop, never a black screen.
                if (XStream.Core.Native.StartupApp.RunningAsShell(desktop.Args ?? [])) XStream.Core.Native.StartupApp.OpenDesktop();
                vm.Party.LeaveNow(); launcher.Stop(); launcher.DropStandby(); _pad.Dispose(); _xbox.Dispose(); vm.AccountsService.Dispose();
            };

            // Another launch handed over (a shortcut, or Vexel opened again): come to the front and start its stream.
            SingleInstance.Listen(args => Dispatcher.UIThread.Post(async () =>
            {
                Console.Error.WriteLine($"Hand-over from another launch: {(args.Length == 0 ? "(no arguments)" : string.Join(' ', args))}");
                if (!window.IsVisible) window.Show();
                var handed = LaunchArgs.Parse(args);
                if (args.Any(a => a.Equals(XStream.Core.Native.CouchMode.Flag, StringComparison.OrdinalIgnoreCase)))
                    vm.Couch.Enter(XStream.Core.Native.CouchStart.CommandLine);
                if (window.WindowState == WindowState.Minimized) window.SetFullScreen(WantFull());
                window.Activate();
                if (!handed.Any || !vm.IsSignedIn) return;
                if (vm.Stream.IsRunning) { vm.Stream.ReturnToGameCommand.Execute(null); return; } // already streaming: back to it
                await vm.LaunchAsync(handed);
            }));
            desktop.Exit += (_, _) => SingleInstance.Stop();

            window.Opened += async (_, _) =>
            {
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_STREAM") is { Length: > 0 } demo)
                    vm.Consoles.Consoles.CollectionChanged += (_, _) =>
                    {
                        if (vm.Consoles.Consoles.FirstOrDefault() is { } first && !vm.Stream.HasHero)
                            vm.Stream.Demo(demo, first.ServerId, first.Name);
                    };
                // XSTREAM_DEMO_GAMES=1|remote-off|starting|cloud|search:text (testing): the Consoles page with sample consoles, "Your games"
                // and a sample cloud library (no network, nothing started); "starting" also shows the connecting screen for a game,
                // "cloud" picks the Cloud filter, "search:halo" searches. With XSTREAM_DEMO_PAGE=Cloud, the Cloud page with the same sample.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_GAMES") is { Length: > 0 } demoGames)
                    DispatcherTimer.RunOnce(() => { vm.DemoSignIn(); vm.Consoles.DemoGames(demoGames); }, TimeSpan.FromSeconds(1.5));
                // XSTREAM_DEMO_HOME=1|<art folder> (testing): Home with sample games from an Xbox, the cloud, a PC and a PS5
                // (no network); give a folder of .jpg/.png files to use them as the art.
                // XSTREAM_DEMO_PAD=ps|switch|xbox (testing): as if that controller were connected (its names, its drawing on Mapping).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PAD") is "ps" or "switch" or "xbox")
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.ControllerKind = Environment.GetEnvironmentVariable("XSTREAM_DEMO_PAD") switch
                        { "ps" => XStream.Core.Input.PadKind.PlayStation, "switch" => XStream.Core.Input.PadKind.Switch, _ => XStream.Core.Input.PadKind.Xbox };
                        vm.Controllers = 1;
                    }, TimeSpan.FromSeconds(1.2));
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_HOME") is { Length: > 0 } demoHome)
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.DemoSignIn(); vm.SelectedNav = vm.Nav[0];
                        if (DemoCatalog() is { } real) vm.Home.DemoOriginal(real.Hero);
                        // XSTREAM_DEMO_BROWSE=1|switch (testing): as if browsing Vexel from the mini player ("switch": pressing Play
                        // on another game, so "End stream and play?" is up). Nothing is streamed.
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BROWSE") is { Length: > 0 } browse)
                        {
                            vm.Stream.Demo("live", "F4000ABC0001", "Living Room");
                            vm.Stream.IsBrowsing = true; vm.Stream.IsAway = true;
                            if (browse == "switch") _ = vm.SwitchPrompt.AskAsync(vm.Home.HeroItems.ElementAtOrDefault(1)?.Title ?? "Starfield", "Living Room");
                        }
                        else if (demoHome == "art") vm.Home.DemoOriginal(Services.ClipsDemo.HomeArt(Path.Combine(Path.GetTempPath(), "vexel-demo-art")));
                        else vm.Home.Demo(demoHome == "1" ? null : demoHome);
                    }, TimeSpan.FromSeconds(1));
                // XSTREAM_DEMO_COUCH=1 (testing): couch mode with sample consoles, games, cloud games and friends (no network,
                // nothing started); "exit", "menu" or "options" also opens that panel; "art" uses made-up games with drawn art; "search" opens search with those. "steam" adds Vexel and the first game to
                // Steam: only ever use it with XSTREAM_STEAM_ROOT set to a test folder.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_COUCH") is { Length: > 0 } demoCouch)
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.DemoSignIn();
                        if (DemoCatalog() is { } real) vm.Couch.Demo(real.Hero, real.Posters);
                        else vm.Couch.Demo(demoCouch is "art" or "search" ? Services.ClipsDemo.HomeArt(Path.Combine(Path.GetTempPath(), "vexel-demo-art")) : null);
                        _pad.FocusDefaultSoon();
                        DispatcherTimer.RunOnce(() =>
                        {
                            if (demoCouch == "search") { vm.Couch.OpenSearch(); vm.Couch.SearchText = "s"; }
                            // "store": the Store tab (with XSTREAM_DEMO_STORE for sample prices); "store-grid" a category; "store-search" its keyboard.
                            else if (demoCouch.StartsWith("store", StringComparison.Ordinal))
                            {
                                vm.Go("Store");
                                if (demoCouch == "store-grid") vm.Store.NextCategory(1);
                                if (demoCouch == "store-panel") DispatcherTimer.RunOnce(vm.Store.OpenPanel, TimeSpan.FromSeconds(0.5));
                                if (demoCouch == "store-search") DispatcherTimer.RunOnce(() => { vm.Couch.OpenSearch(); vm.Couch.SearchText = "star"; }, TimeSpan.FromSeconds(0.5));
                                else if (!vm.Store.DetailOpen && demoCouch != "store-panel") DispatcherTimer.RunOnce(() => _pad.Press(XStream.Core.Xbox.GamepadButtons.DPadRight), TimeSpan.FromSeconds(0.8));
                                else _pad.FocusDefaultSoon();
                            }
                            else if (demoCouch == "art" && Environment.GetEnvironmentVariable("XSTREAM_DEMO_GAME") == "1") vm.Home.ShowDetails?.Invoke(vm.Home.JumpBackIn[0]);
                            else if (demoCouch is "friends" or "party") { vm.Go("Friends"); if (demoCouch == "party") vm.Friends.Tab = "Vexel"; }
                            else if (demoCouch is "notify" or "voice" or "toast")
                            {
                                if (!vm.Party.IsOn) vm.Party.Demo();
                                if (demoCouch == "notify") { vm.Notifications.Demo(); vm.Couch.ToggleNotifications(); }
                                if (demoCouch == "voice") { vm.Party.DemoVoice(); vm.Couch.ToggleParty(); }
                            }
                            else if (demoCouch == "exit") vm.Back();
                            else if (demoCouch == "menu") vm.Couch.ToggleMenu();
                            else if (demoCouch == "options") vm.Couch.ShowOptions(vm.Consoles.Games.FirstOrDefault());
                            else if (demoCouch == "steam" && Environment.GetEnvironmentVariable("XSTREAM_STEAM_ROOT") is { Length: > 0 })
                            {
                                vm.SettingsPage.AddToSteamCommand.Execute(null);
                                vm.Couch.ShowOptions(vm.Consoles.Games.FirstOrDefault());
                                vm.Couch.Options.Last().Command.Execute(null);
                            }
                            // Move right twice so the shot shows the focus on a tile that isn't the first.
                            else { _pad.Press(XStream.Core.Xbox.GamepadButtons.DPadDown); _pad.Press(XStream.Core.Xbox.GamepadButtons.DPadRight); }
                        }, TimeSpan.FromSeconds(1.5));
                    }, TimeSpan.FromSeconds(1.5));
                // XSTREAM_DEMO_PCS=1|pair|empty (testing): sample PCs in PC setup and PC games on Home (see PcServices; no network).
                // Until the Devices page hosts it, PC setup is shown on its own here, so a screenshot can check it.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PCS") is { Length: > 0 })
                    DispatcherTimer.RunOnce(() => { vm.DemoSignIn(); vm.CurrentPage = vm.Pc.Setup; }, TimeSpan.FromSeconds(1.5));
                // XSTREAM_DEMO_CHECK=1 (testing): show the Test connection panel (Sessions page) with a sample result (nothing runs).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_CHECK") is { Length: > 0 }) vm.Consoles.Check.Demo();
                // XSTREAM_DEMO_PAGE=Mapping (testing): open on that page.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PAGE") is { Length: > 0 } page && vm.Nav.FirstOrDefault(n => n.Title == page) is { } nav)
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.SelectedNav = nav;
                        // XSTREAM_DEMO_CLIPS=folder (testing): Clips reads sample captures made there; shown signed out too (no sign-in needed).
                        if (page == "Clips" && Environment.GetEnvironmentVariable("XSTREAM_DEMO_CLIPS") is { Length: > 0 }) vm.DemoSignIn();
                        // XSTREAM_DEMO_SECTION=Sound (testing): on Settings, that tab.
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SECTION") is { Length: > 0 } section) { vm.DemoSignIn(); vm.SettingsPage.ShowSectionCommand.Execute(section); }
                        // XSTREAM_DEMO_SLOT=A (testing): on Mapping, open the second game and that button's picker (nothing is saved).
                        // Shown signed out too, like XSTREAM_DEMO_KEYS (a test data folder has no sign-in).
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SLOT") is { Length: > 0 } slot && vm.Mapping.Games.Count > 1)
                        {
                            vm.DemoSignIn();
                            vm.Mapping.SelectGameCommand.Execute(vm.Mapping.Games[1]);
                            vm.Mapping.PickSlotCommand.Execute(vm.Mapping.Slots.FirstOrDefault(x => x.Label == slot));
                            // XSTREAM_DEMO_SCROLL=120 (testing): scroll the page down this far (a window can't be taller than the screen).
                            if (double.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_SCROLL"), out double down))
                                DispatcherTimer.RunOnce(() =>
                                {
                                    if (Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<MappingView>().FirstOrDefault() is { } mv
                                        && Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(mv).OfType<ScrollViewer>().FirstOrDefault() is { } sv)
                                        sv.Offset = new Vector(0, down);
                                }, TimeSpan.FromSeconds(1));
                        }
                        // XSTREAM_DEMO_KEYS=A (testing): on Mapping, the keyboard & mouse view with that button waiting for a key ("-": none;
                        // "controller": the controller view). Shown even when signed out (a test data folder has no sign-in; the page needs none).
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_KEYS") is { Length: > 0 } key)
                        {
                            vm.DemoSignIn();
                            vm.Mapping.KeyboardView = key != "controller";
                            vm.Mapping.PickSlotCommand.Execute(vm.Mapping.KeySlots.FirstOrDefault(x => x.Label == key));
                        }
                        // XSTREAM_DEMO_STICKS=0.5,0.3 (testing): on Mapping, a pretend left stick there for the live preview (no controller
                        // needed); with XSTREAM_DEMO_MACRO=1 the macro editor is open too. XSTREAM_DEMO_SCROLL scrolls down as for SLOT.
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_STICKS") is { Length: > 0 } sticks)
                        {
                            vm.DemoSignIn();
                            if (vm.Mapping.Games.Count > 1 && Environment.GetEnvironmentVariable("XSTREAM_DEMO_GAMETILE") is "1") vm.Mapping.SelectGameCommand.Execute(vm.Mapping.Games[1]);
                            vm.Mapping.DemoStick(sticks, Environment.GetEnvironmentVariable("XSTREAM_DEMO_MACRO") is "1");
                            if (double.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_SCROLL"), out double down))
                                DispatcherTimer.RunOnce(() =>
                                {
                                    if (Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<MappingView>().FirstOrDefault() is { } mv
                                        && Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(mv).OfType<ScrollViewer>().FirstOrDefault() is { } sv)
                                        sv.Offset = new Vector(0, down);
                                }, TimeSpan.FromSeconds(1));
                        }
                        // XSTREAM_DEMO_TAB=Achievements (testing): on Friends, that tab; XSTREAM_DEMO_GAME=N also opens the Nth game's list.
                        if (page == "Friends" && Environment.GetEnvironmentVariable("XSTREAM_DEMO_TAB") is { Length: > 0 } tab)
                        {
                            vm.Friends.ShowTabCommand.Execute(tab);
                            if (int.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_GAME"), out int n))
                                DispatcherTimer.RunOnce(() => vm.Friends.OpenGameCommand.Execute(vm.Friends.Games.ElementAtOrDefault(n - 1)), TimeSpan.FromSeconds(2.5));
                        }
                    }, TimeSpan.FromSeconds(2));
                // XSTREAM_DEMO_SHELF=options|collections|name|sort|filter:NAME (testing): the Library's panels, with the made-up games.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SHELF") is { Length: > 0 } shelf)
                    DispatcherTimer.RunOnce(() => vm.Couch.DemoShelf(shelf), TimeSpan.FromSeconds(3));
                // XSTREAM_DEMO_PAGE="Play together" (testing): sample invite and name in the Join box (nothing is joined).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PAGE") == "Play together")
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.DemoSignIn();
                        // XSTREAM_DEMO_TOGETHER=ready|host|guest (testing): a pretend stream on the page, made-up names, nothing sent.
                        // The Join box stays empty then (your own invite in it would only confuse).
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_TOGETHER") is { Length: > 0 } together)
                        {
                            vm.Stream.DemoTogether(together);
                            vm.Together.Name = together == "guest" ? "Sam" : "Alex"; // not the computer's user name in a screenshot
                        }
                        else vm.Together.Demo();
                    }, TimeSpan.FromSeconds(2.2));
                // XSTREAM_DEMO_PS=1|register|nohelper (testing): sample PlayStations in the Devices section and on Home (no network,
                // nothing saved); "register" opens pairing for the unpaired one, "nohelper" shows the helper-missing notice.
                // XSTREAM_DEMO_PS_PAGE=1 also shows the setup section as the page (for a screenshot until Devices hosts it).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PS") is { Length: > 0 } demoPs)
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.DemoSignIn();
                        vm.PlayStation.Demo(demoPs);
                        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PS_PAGE") is { Length: > 0 })
                        {
                            window.DataTemplates.Add(new Avalonia.Controls.Templates.FuncDataTemplate<PlayStationSetupViewModel>(
                                (_, _) => new ScrollViewer { Content = new PlayStationSetupView { Margin = new Thickness(36, 32, 36, 36), MaxWidth = 1100 } }));
                            vm.CurrentPage = vm.PlayStation.Setup;
                        }
                    }, TimeSpan.FromSeconds(1.5));
                // XSTREAM_DEMO_ACCOUNTS=1|expired|firstrun|signedout|signin (testing): sample account states, no network, nothing
                // saved. 1 and expired: the Accounts page (expired: the Xbox sign-in has run out; XSTREAM_DEMO_PAGE=Home shows its
                // card there). firstrun: the "Connect your stuff" step. signedout: Home with no Xbox account (PC and PS5 sample
                // games, the connect card). signin: the phone sign-in dialog with a sample code (nothing is asked of Microsoft).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_ACCOUNTS") is { Length: > 0 } demoAccounts)
                    DispatcherTimer.RunOnce(() =>
                    {
                        vm.Accounts.Demo(demoAccounts);
                        vm.IsSignedIn = demoAccounts is "1";
                        if (demoAccounts is "signedout" or "signin" || Environment.GetEnvironmentVariable("XSTREAM_DEMO_PAGE") == "Home")
                        {
                            vm.SelectedNav = vm.Nav[0];
                            vm.Home.Demo(null, xbox: demoAccounts is "1");
                        }
                        else if (demoAccounts is "1" or "expired") vm.OpenAccountsCommand.Execute(null);
                        if (demoAccounts == "signin") _ = vm.PhoneSignIn.ConnectAsync(vm.Accounts.Xbox.Provider);
                        _pad.FocusDefaultSoon();
                    }, TimeSpan.FromSeconds(1.2));
                // XSTREAM_DEMO_ADDAPP=1 (testing): open "Add an app" over Home (the real apps on this computer).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_ADDAPP") == "1") vm.AddApp.Open();
                // XSTREAM_DEMO_QUICK=1 (testing): open the quick menu (XSTREAM_HANDHELD="ROG Ally X" pretends to be one).
                // XSTREAM_DEMO_PLAYING=title (testing): pretend that game is being streamed, so its profile shows.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PLAYING") is { Length: > 0 } playing)
                    DispatcherTimer.RunOnce(() => vm.Power.SetStream("stream:" + playing, playing), TimeSpan.FromSeconds(2.5));
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_QUICK") == "1") DispatcherTimer.RunOnce(() =>
                {
                    vm.QuickMenu.Open();
                    if (int.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_TAB"), out int tab)) vm.QuickMenu.Tab = tab; // and that tab
                    // XSTREAM_DEMO_BUTTONSETUP=asking|testing|done|failed (testing): the handheld button's setup at that point.
                    if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_BUTTONSETUP") is { Length: > 0 } bs) vm.QuickMenu.ButtonSetup.Demo(bs);
                }, TimeSpan.FromSeconds(3));
                // XSTREAM_DEMO_PART=macros (testing): that section of the page (Devices, Controls, Play together).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_PART") is { Length: > 0 } part) DispatcherTimer.RunOnce(() =>
                {
                    foreach (var sv in window.GetVisualDescendants().OfType<Controls.SectionedView>()) sv.Section = part;
                }, TimeSpan.FromSeconds(4));
                // XSTREAM_DEMO_SHOT=file.png (testing): save the window as it looks after a few seconds (XSTREAM_DEMO_SHOT_DELAY), then quit.
                // XSTREAM_DEMO_SCROLL=pixels (testing): scroll the page down that far first (e.g. to Mapping's DualSense card).
                // XSTREAM_DEMO_OVERLAY=1 (testing): quick settings in its overlay window, as over a game (the shot is of it).
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_OVERLAY") == "1") DispatcherTimer.RunOnce(() =>
                {
                    overlay ??= new OverlayWindow { DataContext = vm.QuickMenu };
                    vm.QuickMenu.InOverlay = true;
                    vm.QuickMenu.Open();
                    overlay.ShowOverGame(window, keepGameInFront: false);
                    _pad.Target = overlay;
                }, TimeSpan.FromSeconds(3));
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SHOT") is { Length: > 0 } shot)
                    DispatcherTimer.RunOnce(() =>
                    {
                        if (double.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_SCROLL"), out double down))
                        {
                            foreach (var sv in window.GetVisualDescendants().OfType<ScrollViewer>().Where(v => v.Extent.Height > v.Viewport.Height + 1))
                                sv.Offset = new Vector(sv.Offset.X, Math.Min(down, sv.Extent.Height - sv.Viewport.Height));
                            window.UpdateLayout();
                        }
                        Window target = vm.QuickMenu.InOverlay && overlay is not null ? overlay : window;
                        double k = target.RenderScaling;
                        using var rtb = new Avalonia.Media.Imaging.RenderTargetBitmap(
                            new PixelSize((int)(target.Bounds.Width * k), (int)(target.Bounds.Height * k)), new Vector(96 * k, 96 * k));
                        rtb.Render(target);
                        rtb.Save(shot);
                        desktop.Shutdown();
                    }, TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("XSTREAM_DEMO_SHOT_DELAY"), out var delay) ? delay : 8));
                // XSTREAM_DEMO_SIZE=1400x1200 (testing): open the window at this size, so a screenshot shows a whole page.
                if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_SIZE")?.Split('x') is [var dw, var dh] && double.TryParse(dw, out double ww) && double.TryParse(dh, out double wh))
                { window.Width = ww; window.Height = wh; }
                else if (WantFull()) window.SetFullScreen(true);
                UpdatePad();
                _pad.FocusDefaultSoon();
                if (vm.IsSignedIn) PrepareSoon(800);
                await vm.StartupAsync();
                // Shortcut from Steam / Armoury Crate / a desktop icon (see LaunchArgs): straight into that stream.
                var launch = LaunchArgs.Parse(desktop.Args ?? []);
                if (launch.Any && vm.IsSignedIn && !vm.Stream.IsRunning) await vm.LaunchAsync(launch);
                // "Connect on launch": straight into the last console (B or Cancel on the connecting screen stays here).
                else if (settings.Current.AutoConnect && vm.IsSignedIn && !vm.Stream.IsRunning)
                    vm.Consoles.StreamLast(settings.Current.LastServerId);
            };
            return window;
        }
    }

    /// <summary>
    /// XSTREAM_DEMO_CATALOG=folder (README pictures): real games for the Home and couch demos, from a folder of art
    /// downloaded from the public catalogue: order.txt (titles, in order), hero/&lt;title&gt;.jpg and poster/&lt;title&gt;.jpg.
    /// The first twelve are the demo's games; all of them fill couch mode's cloud row.
    /// </summary>
    private static (Dictionary<string, string> Hero, Dictionary<string, string> Posters)? DemoCatalog()
    {
        if (Environment.GetEnvironmentVariable("XSTREAM_DEMO_CATALOG") is not { Length: > 0 } dir || !File.Exists(Path.Combine(dir, "order.txt"))) return null;
        var names = File.ReadAllLines(Path.Combine(dir, "order.txt")).Where(n => n.Length > 0).ToList();
        var hero = names.Where(n => File.Exists(Path.Combine(dir, "hero", n + ".jpg"))).ToDictionary(n => n, n => Path.Combine(dir, "hero", n + ".jpg"));
        var posters = names.Skip(5).Where(n => File.Exists(Path.Combine(dir, "poster", n + ".jpg"))).ToDictionary(n => n, n => Path.Combine(dir, "poster", n + ".jpg"));
        return (hero, posters);
    }

    /// <summary>Mac app menu › About Vexel: the project page (version, releases, help).</summary>
    private void OnAboutClicked(object? sender, EventArgs e) => Services.Platform.Open("https://github.com/tjrchampion/vexel");
}
