using XStream.Core.Config;
using XStream.Core.Input;
using XStream.Core.Rtp;
using XStream.Core.Stability;
using XStream.Core.Together;
using XStream.Core.Video;
using XStream.Core.Xbox;
using XStream.Player;
using XStream.WebRtc;

// xstream - command-line client. Connects to your console and prints live stability stats.
// The launcher UI (src/XStream.App) does the same with a window; both share XStream.Player.
// play uses settings.json (written by the launcher) unless profile/maxMbps are given here.
//
//   xstream login                      sign in with a code (approve on your phone)
//   xstream consoles                   list consoles on your account
//   xstream play <serverId> [profile] [maxMbps]   (or cloud:<titleId> for Xbox Cloud Gaming)
//        profile: competitive | balanced | smooth (default: from settings, balanced)
//        Every session is logged to ~/.xstream/logs/<date>-<profile>.csv (+ .summary.json)
//   xstream games [console] [--all]   that console's installed games Vexel can start (store product ids); --all: what's left out
//   xstream launch <console> <productId>   wake the console and start that game on it (no stream)
//   xstream library [--raw]           recently played games + art (what the connecting screen shows)
//   xstream installed [launch <id>]   games installed on this computer (Steam, Epic, GOG, Heroic, apps), or start one
//   xstream installed add <path>      put an app on Home (Discord.app, an .exe or shortcut, a .desktop file)
//   xstream handheld                  which handheld this is, how its power limit and brightness are set, what's being played
//   xstream handheld tdp <watts>      set the power limit ("xstream handheld setup": the one-time permission step)
//   xstream handheld brightness <0-100>   set the built-in screen's brightness
//   xstream handheld mode <quiet|balanced|performance>   the performance mode (maker's, Linux's or Windows' own)
//   xstream handheld fan <max|auto>   the fan at full speed, or back to automatic (where the handheld allows it)
//   xstream handheld lights <#RRGGBB|off>   the handheld's lights (ROG Ally's sticks)
//   xstream handheld boost <on|off>   the processor's boost
//   xstream handheld controller <gamepad|desktop>   the ROG Ally's controller mode
//   xstream handheld amd [afmf on|off | rsr on|off | limit <fps>|off]   AMD's driver settings (Windows, AMD graphics)
//   xstream boot-sound [file.wav]     the startup sound, as a WAV
//   xstream ui-sounds [play|file.wav] the navigation sounds, a second apart: played here, or as a WAV
//   xstream boost [apply|restore]     the gaming boost: what it would close, or do it / put it all back
//   xstream cloud [n]                  Xbox Cloud Gaming access and games (read-only)
//   xstream messages [who] [--shape]  Xbox messages, read-only: the inbox, or one conversation (gamertag or xuid);
//                                      --shape prints only the reply's structure (what people wrote is left out). Sends nothing.
//   xstream report [file.csv]          summary of a session (latest if no file given)
//   xstream pad                        controller test: live state, poll rate, input pipeline latency
//   xstream video-test [file.h264]     decode + window test (built-in test pattern if no file)
//   video-test --screenshot            saves one picture to Pictures/XStream after 2 s (checks the screenshot path)
//   video-test --kbm                   keyboard & mouse as a controller: click to capture, prints the pad it makes (sends nothing)
//   xstream together-host [file.h264] [--loss N] [--panel]   Play together with no console (prints the invite and guests' input)
//   xstream together-join <invite|@file> [--loss N]          join it (or a real stream) as a guest
//   xstream live-test <rtmp(s)://host/app> <key> [file.h264] [--seconds N]   Go live with no console (test pattern + tone)
//   video-test --pattern colours       colour-blindness test card (digits on confusable backgrounds) instead of plain colours
//   video-test --color-filter <mode>   off | deuteranopia | protanopia | tritanopia (--color-strength 0-1, default 1)
//   video-test --mini                  start as the mini player (F8 toggles it; double-click it to go back)
//   video-test --overlay touch         on-screen touch controls (always on), with pretend fingers on a stick, A and RT;
//                                      real touches work too and the pad they make is printed
//   video-test --screenshot-to <file>  like --screenshot, saved to that file
//   xstream pc list|add|pair <host>|apps <host>|stream <host> <app>|quit <host>|fake-host   gaming PCs running Sunshine (see PcCommands)
//   xstream ps discover|register <ip>|wake <ip>|stream <ip>|standby <ip>   PlayStation Remote Play (see PsHarness.cs)
//   xstream ps fake | ps stream --fake  a pretend PlayStation on 127.0.0.1, or the whole flow against one in-process
//   play/video-test options: --windowed  --headless (no video)  --software (no GPU decode)  --vsync

if (args.Length == 3 && args[0] == XStream.Core.Handheld.ElevatedHelper.Arg) return XStream.Core.Handheld.ElevatedHelper.Run(args[1], args[2]);

var dir = AppPaths.Root;
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var auth = new XboxAuth(http);
var store = new TokenStore(auth);
string cmd = args.Length > 0 ? args[0] : "help";

try
{
    switch (cmd)
    {
        case "login":
        {
            var prompt = await auth.StartDeviceCodeAsync();
            Console.WriteLine($"Go to {prompt.VerificationUri} and enter code: {prompt.UserCode}");
            var t = await auth.PollDeviceCodeAsync(prompt);
            store.Save(t);
            Console.WriteLine("Signed in. Tokens saved to " + XStream.Core.Security.SecretStore.Default.Name);
            break;
        }
        case "boost":
        {
            string sub = args.Length > 1 ? args[1] : "";
            if (sub == "apply")
            {
                var (_, steps) = await XStream.Core.Boost.GameBoost.ApplyAsync(XStream.Core.Boost.BoostOptions.Load(), Console.Error.WriteLine);
                foreach (var st in steps) Console.WriteLine($"{(st.Done ? "done" : "skip"),-5} {st.Title}: {st.Detail}");
                Console.WriteLine("Put it back with: xstream boost restore");
                break;
            }
            if (sub == "restore") { await XStream.Core.Boost.GameBoost.RestoreAsync(null, Console.WriteLine); Console.WriteLine("Restored"); break; }
            var (free, total, plugged, battery) = XStream.Core.Boost.GameBoost.Check();
            Console.WriteLine($"Memory: {free?.ToString("0.0") ?? "?"} GB free of {total?.ToString("0.0") ?? "?"} GB; {(plugged ? "plugged in" : "on battery")} {battery?.ToString() ?? ""}%");
            var running = XStream.Core.Boost.GameBoost.Running();
            Console.WriteLine(running.Count == 0 ? "No background apps to close" : "Would close: " + string.Join(", ", running.Select(r => r.App.Name)));
            foreach (var h in XStream.Core.Boost.HeavyApps.Find()) Console.WriteLine($"Using a lot (offered, never closed by itself): {h.Name}, {h.Usage}");
            if (OperatingSystem.IsWindows())
                Console.WriteLine("Services running: " + string.Join(", ", XStream.Core.Boost.GameBoost.Services.Where(s => XStream.Core.Boost.GameBoost.ServiceRunning(s.Name)).Select(s => s.Title)));
            break;
        }
        case "boot-sound":
        {
            // The startup sound as a WAV, to listen to it.
            string file = args.Length > 1 ? args[1] : "vexel-boot.wav";
            File.WriteAllBytes(file, XStream.Core.Audio.BootSound.Wav());
            Console.WriteLine($"Wrote {file}");
            break;
        }
        case "ui-sounds":
        {
            if (args.Length > 1 && args[1] == "play")
            {
                // Through the launcher's own player, to check it on this computer.
                XStream.Core.Audio.UiSounds.Enabled = true;
                XStream.Core.Audio.UiSounds.Log = Console.WriteLine;
                foreach (var s in Enum.GetValues<XStream.Core.Audio.UiSound>())
                {
                    Console.WriteLine(s);
                    XStream.Core.Audio.UiSounds.Play(s);
                    Thread.Sleep(900);
                }
                break;
            }
            string file = args.Length > 1 ? args[1] : "vexel-ui-sounds.wav";
            File.WriteAllBytes(file, XStream.Core.Audio.UiSounds.Wav());
            Console.WriteLine($"Wrote {file}: {string.Join(", ", Enum.GetNames<XStream.Core.Audio.UiSound>())}");
            break;
        }
        case "handheld":
        {
            var device = XStream.Core.Handheld.HandheldDevice.Current;
            var limit = XStream.Core.Handheld.PowerLimits.For(device);
            var bright = XStream.Core.Handheld.Brightness.ForThisComputer();
            var perf = XStream.Core.Handheld.Performance.For(device);
            string sub = args.Length > 1 ? args[1] : "";
            if (sub == "mode" && args.Length > 2)
            {
                if (perf is not { HasModes: true }) throw new Exception("No performance modes on this computer");
                int m = args[2] switch { "quiet" => 0, "balanced" => 1, "performance" => 2, _ => throw new Exception("quiet, balanced or performance") };
                Console.WriteLine((await perf.SetModeAsync(m)) ?? $"Performance mode: {args[2]} ({perf.Method})");
                break;
            }
            if (sub == "lights" && args.Length > 2)
            {
                if (XStream.Core.Handheld.Lighting.For(device) is not { } lt) throw new Exception("No lights Vexel can set here");
                Console.WriteLine((await lt.SetAsync(args[2])) ?? $"Lights: {args[2]} ({lt.Method})");
                break;
            }
            if (sub == "amd")
            {
                var amd = XStream.Core.Handheld.AmdGraphics.Open(Console.Error.WriteLine) ?? throw new Exception("No AMD driver settings here (Windows with AMD graphics only)");
                string what = args.Length > 2 ? args[2] : "", value = args.Length > 3 ? args[3] : "";
                string? result = what switch
                {
                    "afmf" => amd.SetFrameGeneration(value == "on") ?? $"Fluid Motion Frames {value}",
                    "rsr" => amd.SetSuperResolution(value == "on") ?? $"Radeon Super Resolution {value}",
                    "limit" => amd.SetFrameLimit(int.TryParse(value, out int fps) ? fps : null) ?? $"Frame rate limit {(int.TryParse(value, out int f2) ? f2 + " fps" : "off")}",
                    _ => $"Fluid Motion Frames: {(amd.HasFrameGeneration ? amd.FrameGeneration ? "on" : "off" : "not supported")}\n" +
                         $"Radeon Super Resolution: {(amd.HasSuperResolution ? amd.SuperResolution ? "on" : "off" : "not supported")}\n" +
                         $"Frame rate limit: {(amd.HasFrameLimit ? amd.FrameLimit is { } fl ? fl + " fps" : "off" : "not supported")}",
                };
                Console.WriteLine(result);
                break;
            }
            if (sub == "controller" && args.Length > 2 && args[2] is "gamepad" or "desktop")
            {
                Console.WriteLine((await XStream.Core.Handheld.ControllerMode.SetAsync(args[2])) ?? $"Controller mode: {args[2]}");
                break;
            }
            if (sub == "boost" && args.Length > 2)
            {
                if (XStream.Core.Handheld.CpuBoost.ForThisComputer() is not { } cb) throw new Exception("No CPU boost switch here");
                Console.WriteLine((await cb.SetAsync(args[2] == "on")) ?? $"CPU boost {args[2]} ({cb.Method})");
                break;
            }
            if (sub == "fan" && args.Length > 2)
            {
                if (perf is not { CanMaxFan: true }) throw new Exception("This computer's fan can't be set from Vexel");
                Console.WriteLine((await perf.SetFanAsync(args[2] == "max")) ?? $"Fan: {(args[2] == "max" ? "full speed" : "automatic")}");
                break;
            }
            if (sub == "tdp" && args.Length > 2 && int.TryParse(args[2], out int w))
            {
                if (limit is null) throw new Exception("No power limit on this computer");
                Console.WriteLine((await limit.SetAsync(w)) ?? $"Power limit set to {XStream.Core.Handheld.PowerLimits.Describe(limit, Math.Clamp(w, limit.Min, limit.Max))} ({limit.Method})");
                break;
            }
            if (sub == "setup")
            {
                if (limit is null) throw new Exception("No power limit on this computer");
                Console.WriteLine((await limit.SetUpAsync()) ?? "Done");
                break;
            }
            if (sub == "brightness" && args.Length > 2 && int.TryParse(args[2], out int b))
            {
                if (bright is null) throw new Exception("No built-in screen brightness here");
                Console.WriteLine(bright.Set(b) ?? $"Brightness {b}% ({bright.Method})");
                break;
            }
            var dmi = XStream.Core.Handheld.DmiInfo.Read();
            Console.WriteLine($"Firmware:   {dmi.Vendor} | {dmi.Product} | {dmi.Board} | {dmi.Version} | CPU {dmi.Cpu}");
            Console.WriteLine($"Handheld:   {(device is null ? "not one Vexel knows" : $"{device.Name} ({device.MinWatts}-{device.MaxWatts} W, default {device.DefaultWatts})")}");
            Console.WriteLine($"Power:      {(limit is null ? "none" : $"{limit.Method}, {XStream.Core.Handheld.PowerLimits.Describe(limit, limit.Min)} to {XStream.Core.Handheld.PowerLimits.Describe(limit, limit.Max)}, {limit.State}{(limit.Hint is { } h ? " - " + h : "")}")}");
            Console.WriteLine($"Performance:{(perf is null ? " none" : $" {perf.Method}, {perf.State}, modes {perf.HasModes} (now {(perf.Current is { } cm ? XStream.Core.Handheld.Performance.ModeNames[cm] : "?")}), full fan {perf.CanMaxFan}")}");
            var vol = XStream.Core.Handheld.Volume.ForThisComputer();
            var disp = XStream.Core.Handheld.Display.ForThisComputer();
            var boost = XStream.Core.Handheld.CpuBoost.ForThisComputer();
            var lights = XStream.Core.Handheld.Lighting.For(device);
            Console.WriteLine($"Volume:     {(vol is null ? "none" : $"{vol.Method}, now {vol.Get()?.ToString() ?? "?"}%, mic muted {vol.MicMuted()?.ToString() ?? "?"}")}");
            Console.WriteLine($"Display:    {(disp is null ? "none" : $"{disp.Method}, now {disp.Current()?.ToString() ?? "?"}, {disp.Modes().Count} modes{(disp.Unavailable is { } du ? " - " + du : "")}")}");
            Console.WriteLine($"CPU boost:  {(boost is null ? "none" : $"{boost.Method}, {boost.State}, on {boost.Get()?.ToString() ?? "?"}")}");
            Console.WriteLine($"Lights:     {(lights is null ? "none" : $"{lights.Method}, {lights.State}")}");
            Console.WriteLine($"Brightness: {(bright is null ? "none" : $"{bright.Method}, now {bright.Get()?.ToString() ?? "?"}%")}");
            var games = XStream.Core.Local.InstalledGames.Scan();
            var running = XStream.Core.Handheld.RunningGames.Find(games, Console.Error.WriteLine);
            foreach (var r in XStream.Core.Handheld.RunningGames.All(games, new XStream.Core.Local.HomeApps().Added))
                Console.WriteLine($"Running:    {r.Game.Title} (pid {r.ProcessId?.ToString() ?? "?"}) {r.Program}");
            Console.WriteLine($"Playing:    {(running is null ? "nothing Vexel can see" : $"{running.Game.Title} (pid {running.ProcessId?.ToString() ?? "?"}, {running.Program ?? "Steam says so"})")}");
            break;
        }
        case "installed":
        {
            if (args.Length >= 3 && args[1] == "add")
            {
                var app = XStream.Core.Local.AppCatalog.FromPath(args[2]) ?? throw new Exception("Vexel can't start " + args[2]);
                if (XStream.Core.Local.AppCatalog.IconFor(app, Path.Combine(AppPaths.Root, "local-art")) is { } icon) app = app with { ArtPath = icon };
                new XStream.Core.Local.HomeApps().Add(app);
                Console.WriteLine($"Added {app.Title} to Home ({app.Id})");
                break;
            }
            var found = XStream.Core.Local.InstalledGames.Scan(log: Console.Error.WriteLine);
            if (args.Length >= 3 && args[1] == "launch")
            {
                var g = found.FirstOrDefault(x => x.Id == args[2]) ?? throw new Exception("No installed game " + args[2]);
                XStream.Core.Local.InstalledGames.Start(g.Launch);
                Console.WriteLine("Started " + g.Title);
                break;
            }
            foreach (var g in found)
                Console.WriteLine($"{XStream.Core.Local.InstalledGames.StoreName(g.Store),-10} {g.Title,-36} {g.LastPlayed:yyyy-MM-dd} {(g.Playtime is { } t ? $"{t.TotalHours:0.#} h" : ""),-8} {g.Id}  art={(g.ArtPath is null ? "-" : "yes")} hero={(g.HeroPath is null ? "-" : "yes")}");
            Console.WriteLine($"{found.Count} installed");
            break;
        }
        case "library":
        {
            var (authz, xuid) = await store.GetWebTokenAsync();
            if (args.Contains("--raw"))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://titlehub.xboxlive.com/users/xuid({xuid})/titles/titlehistory/decoration/image?maxItems=5");
                req.Headers.Add("Authorization", authz); req.Headers.Add("x-xbl-contract-version", "2");
                Console.WriteLine(await (await http.SendAsync(req)).Content.ReadAsStringAsync());
                break;
            }
            var now = await XboxLibrary.GetNowPlayingAsync(http, authz, xuid);
            Console.WriteLine(now is { } np ? $"Now playing on Xbox: {np.Name} ({np.TitleId})" : "Now playing on Xbox: nothing (or console off)");
            foreach (var g in await XboxLibrary.GetRecentAsync(http, authz, xuid, AppSettings.Load().Locale))
                Console.WriteLine($"{g.LastPlayed:yyyy-MM-dd}  {g.Name,-40} {g.HeroUrl}");
            break;
        }
        case "cloud":
        {
            // Xbox Cloud Gaming: which offering this account gets, and its games (read-only; starts nothing).
            var settings = AppSettings.Load();
            var (cc, ct2) = await store.CreateCloudClientAsync(http, settings);
            Console.WriteLine($"Cloud gaming: {ct2.CloudOffering} via {ct2.CloudHost}");
            var all = await cc.GetCloudTitlesAsync();
            var recent = await cc.GetCloudTitlesAsync(recent: true);
            if (args.Contains("--regions"))
            {
                // Which xCloud regions this account is offered, and how far each is (TCP connect time to its API host).
                var t0 = store.Load()!;
                var raw = await auth.GetStreamingTokenAsync(t0, "xgpuweb");
                foreach (var r in auth.LastRegions)
                    Console.WriteLine($"  {r.Name,-16} {(r.IsDefault ? "default" : "       ")} {await XStream.Core.Xbox.CloudRegions.MeasureMsAsync(r.BaseUri),6:F0} ms  {r.BaseUri}");
                break;
            }
            if (args.Contains("--ids")) { foreach (var t in all.Take(5)) Console.WriteLine($"  {t.TitleId} {t.ProductId} entitled={t.Entitled}"); Console.WriteLine($"{all.Count} titles"); break; }
            var games = await XboxLibrary.ResolveCloudGamesAsync(http, all, settings.Locale);
            Console.WriteLine($"{all.Count} titles, {all.Count(t => t.Entitled)} playable, {recent.Count} recently played");
            foreach (var g in games.Where(g => g.Entitled).Take(int.TryParse(args.Skip(1).FirstOrDefault(), out var n) ? n : 12))
                Console.WriteLine($"  {g.TitleId,-28} {g.Name,-42} {(g.FreeToPlay ? "free" : "")} {(g.PosterUrl is null ? "(no art)" : "")}");
            break;
        }
        case "consoles":
        {
            if (!store.SignedIn) throw new XboxApiException("Not signed in. Run: xstream login", 401);
            var (client, _) = await store.CreateClientAsync(http, AppSettings.Load());
            foreach (var c in await client.GetConsolesAsync())
                Console.WriteLine($"{c.ServerId}  {c.DeviceName,-20} {c.ConsoleType,-14} {c.PowerState}{(c.WirelessWarning ? "  (console on Wi-Fi: wire it for best results)" : "")}");
            break;
        }
        case "games" or "launch":
        {
            // Console remote control (xccs.xboxlive.com), for checking "Your games" against a real console:
            //   games [console]               the console's power state and its installed games, with store product ids
            //   launch <console> <productId>  wake it if needed, then start that game on it (no stream)
            // <console> is a name or id from the remote-control list (default: the first). Tokens are never printed.
            if (!store.SignedIn) throw new XboxApiException("Not signed in. Run: xstream login", 401);
            var control = new XboxConsoleControl(http, async ct => (await store.GetWebTokenAsync(ct)).Authorization);
            var remote = await control.GetConsolesAsync();
            foreach (var x in remote) Console.WriteLine($"{x.Id}  {x.Name,-20} {x.PowerState,-17} remote features {(x.RemoteManagementEnabled ? "on" : "OFF")}");
            string? want = args.Length > 1 ? args[1] : null;
            var target = want is null ? remote.FirstOrDefault()
                : remote.FirstOrDefault(x => x.Id.Equals(want, StringComparison.OrdinalIgnoreCase) || x.Name.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (target is null) { Console.WriteLine(want is null ? "No consoles accept remote commands." : $"No console called \"{want}\"."); return 1; }
            if (cmd == "launch")
            {
                if (args.Length < 3) { Console.WriteLine("xstream launch <console> <productId>   (see `xstream games` for ids)"); return 1; }
                Console.WriteLine($"Starting {args[2]} on {target.Name}…");
                await control.StartGameAsync(target.Id, args[2], line => Console.WriteLine("  " + line));
                Console.WriteLine("Done: the console accepted the launch.");
                break;
            }
            var installed = await control.GetInstalledAsync(target.Id);
            IReadOnlyList<LibraryGame> recent = [];
            try
            {
                var (authz, xuid) = await store.GetWebTokenAsync();
                recent = await XboxLibrary.GetRecentAsync(http, authz, xuid, AppSettings.Load().Locale, max: 60);
            }
            catch (XboxApiException ex) { Console.WriteLine("(title history unavailable: " + ex.Message.Split('\n')[0] + ")"); }
            var games = ConsoleGames.Merge(installed, recent);
            Console.WriteLine($"\n{target.Name}: {installed.Count} installed items, {games.Count} games Vexel can start");
            foreach (var g in games)
                Console.WriteLine($"  {g.ProductId,-14} {g.Name,-44} {(g.LastPlayed is { } lp ? $"played {lp:yyyy-MM-dd}" : ""),-18} {(g.HeroUrl is null ? "(no art)" : "")}");
            if (args.Contains("--all"))
                foreach (var a in installed.Where(a => !games.Any(g => g.ProductId == a.ProductId)))
                    Console.WriteLine($"  (left out) {a.ProductId,-14} {a.Name,-40} game={a.IsGame} parent={a.ParentId ?? "-"}");
            break;
        }
        case "play" when args.Length >= 2:
        {
            // Runs on the main thread (no 'await'): macOS requires the video window to be created and driven there.
            var pos = args.Where(a => !a.StartsWith("--")).ToArray();
            var settings = AppSettings.Load();
            var profile = pos.Length > 2 ? Enum.Parse<StreamProfile>(pos[2], ignoreCase: true) : settings.Profile;
            double maxMbps = pos.Length > 3 ? double.Parse(pos[3]) : settings.MaxMbps;
            settings = settings with { Profile = profile, MaxMbps = maxMbps };
            // --latency-test=N: press D-pad right/left N times on the dashboard and time press -> changed picture.
            if (args.FirstOrDefault(a => a.StartsWith("--latency-test=")) is { } lt)
                Environment.SetEnvironmentVariable("XSTREAM_LATENCY_TEST", lt["--latency-test=".Length..]);
            // --resolution=max|1080|720 overrides the saved setting for this session.
            if (args.FirstOrDefault(a => a.StartsWith("--resolution=")) is { } res)
                settings = settings with { Resolution = res["--resolution=".Length..].ToLowerInvariant() switch
                {
                    "1080" or "1080p" => StreamResolution.R1080, "720" or "720p" => StreamResolution.R720, _ => StreamResolution.Max,
                } };
            // "cloud:<titleId>" streams that game from Xbox Cloud Gaming (see `xstream cloud` for title ids).
            string? cloudTitle = pos[1].StartsWith(PlayerHost.CloudPrefix) ? pos[1][PlayerHost.CloudPrefix.Length..] : null;
            var (client, tokens) = cloudTitle is null
                ? store.CreateClientAsync(http, settings).GetAwaiter().GetResult()
                : store.CreateCloudClientAsync(http, settings).GetAwaiter().GetResult();
            var options = PlayerOptions.From(settings, pos[1]) with
            {
                CloudTitleId = cloudTitle,
                Fullscreen = args.Contains("--windowed") ? false : settings.Fullscreen,
                VSync = args.Contains("--no-vsync") ? false : args.Contains("--vsync") || settings.VSync,
                Sharpen = args.FirstOrDefault(a => a.StartsWith("--clarity=")) is { } c ? int.Parse(c["--clarity=".Length..]) : (int)settings.Clarity,
                HardwareDecode = !args.Contains("--software") && settings.HardwareDecode,
                Headless = args.Contains("--headless"),
                // --enhance=0|1: Enhance off/on for this session (A/B).
                Enhance = args.FirstOrDefault(a => a.StartsWith("--enhance=")) is { } en ? en != "--enhance=0" : settings.Enhance,
            };

            var player = new PlayerSession();
            player.StageChanged += (st, m) => Console.WriteLine($"[{st}] {m.Replace("{view}", "View").Replace("{menu}", "Menu")}");
            player.Log += Console.WriteLine;
            player.Info += i =>
            {
                Console.WriteLine($"Audio: {i.Audio}. Video: {i.Decoder} decode, {i.Renderer} renderer. Controller: {i.Controller}, channel: " +
                    (i.LowLatencyInput ? "unordered/no-retransmit (patched SIPSorcery)" : "ordered/reliable (run scripts/get-sipsorcery to enable the low-latency channel)"));
                Console.WriteLine($"Bitrate caps (REMB) negotiated: {i.Remb}. Packet resend (NACK) negotiated: {i.Nack}. Logging to {i.LogPath}.");
                Console.WriteLine("Press Esc in the window (or Enter here) to stop.");
            };
            player.Stats += s => Console.WriteLine(
                $"{s.TimeS,6:F1}s  {s.Mbps,5:F1} Mbps (cap {s.CapMbps,4:F1})  loss {s.LossPct,4:F1}%  ping {s.PingMs,3:F0}ms  jitter {s.JitterMs,4:F1}ms  " +
                $"buffer {s.BufferMs,3:F0}ms  {s.VideoHeight}p {s.Fps,3:F0}fps net->screen {s.NetToScreenP50Ms:F1}/{s.NetToScreenP99Ms:F1}ms decode {s.DecodeMs:F1}ms audio {s.AudioQueuedMs:F0}ms  " +
                $"{s.Link}  pad {s.Pads} @{s.PadHz:F0}Hz p99 {s.PadP99Us:F0}us  {s.Verdict}");
            player.Ended += (sum, path) => PrintSummary(sum, path);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; player.Stop(); };
            new Thread(() => { Console.ReadLine(); player.Stop(); }) { IsBackground = true }.Start();
            // --seconds=N: stop by itself after N seconds of streaming (tests).
            if (args.FirstOrDefault(a => a.StartsWith("--seconds=")) is { } secs)
                _ = Task.Delay(TimeSpan.FromSeconds(double.Parse(secs["--seconds=".Length..], System.Globalization.CultureInfo.InvariantCulture))).ContinueWith(_ => player.Stop());
            return player.Run(options, client, () => auth.GetTransferTokenAsync(tokens));
        }
        case "pc":
            // Gaming PCs (Sunshine): list, pair, apps, stream, quit, and a fake PC to test with (see PcCommands).
            return await PcCommands.Run(args);
        case "together-host":
            // Play together with no console: the test pattern (or an .h264 file) shared through a real host.
            return TogetherHarness.Host(args);
        case "live-test":
            // Go live with no console: the test pattern (or an .h264 file) and a tone to a (local) RTMP server.
            return LiveHarness.Run(args);
        case "ps":
            // PlayStation Remote Play: discover, register, wake, stream, standby, and a fake console for testing.
            return PsHarness.Run(args);
        case "together-invite":
            return TogetherHarness.MakeInvite(args);
        case "together-join":
            // The real guest player, joining a together-host (or a real stream's invite).
            return TogetherHarness.Join(args);
        case "mics":
            // The microphones Vexel can use (Settings > Sound and controls > Which microphone).
            foreach (var m in XStream.Core.Audio.Microphone.Devices()) Console.WriteLine(m);
            break;
        case "link":
            // This device's connection as the connection check sees it (wired / Wi-Fi band, signal, link speed).
            Console.WriteLine(XStream.Core.Diagnostics.LocalLink.Detect() is var l ? $"{l.Describe()}  (channel {l.Channel}, {l.RssiDbm} dBm)" : "");
            break;
        case "messages":
        {
            // Read-only: nothing is sent or marked as read. Tokens are never printed.
            if (!store.SignedIn) throw new XboxApiException("Not signed in. Run: xstream login", 401);
            var messaging = new XboxMessaging(http, ct => store.GetWebTokenAsync(ct));
            var contacts = new MessageContacts(new XboxSocial(http, ct => store.GetWebTokenAsync(ct)), messaging, AppSettings.Load().Locale);
            var json = new System.Text.Json.JsonSerializerOptions { WriteIndented = true };
            string? who = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--"));
            if (who is null && args.Contains("--shape")) { Console.WriteLine(XboxMessaging.Shape(await messaging.GetInboxJsonAsync())!.ToJsonString(json)); break; }
            var inbox = await messaging.GetInboxAsync();
            await contacts.ResolveAsync(inbox);
            var now = DateTimeOffset.UtcNow;
            if (who is null)
            {
                Console.WriteLine($"{inbox.Conversations.Count} conversations, {inbox.UnreadCount} unread");
                foreach (var c in inbox.Conversations)
                {
                    var (name, fav) = contacts.Get(c.OtherXuid);
                    string last = c.Last is not { } m ? "" : (m.SenderXuid == messaging.MyXuid ? "You: " : "") + (m.IsInvite ? $"[invite: {m.InviteGame}] " : "") + m.Text;
                    Console.WriteLine($"{(c.Unread ? "*" : " ")} {name + (fav ? " ★" : ""),-22} {XboxSocial.Ago(now - c.At),-9} {c.OtherXuid}  {last}");
                }
                break;
            }
            var target = inbox.Conversations.Select(c => c.OtherXuid).FirstOrDefault(x => x == who || contacts.Get(x).Name.Equals(who, StringComparison.OrdinalIgnoreCase))
                         ?? (who.All(char.IsAsciiDigit) ? who : null);
            if (target is null) { Console.WriteLine($"No conversation with \"{who}\" in the inbox."); return 1; }
            if (args.Contains("--shape")) { Console.WriteLine(XboxMessaging.Shape(await messaging.GetConversationJsonAsync(target))!.ToJsonString(json)); break; }
            foreach (var m in await messaging.GetConversationAsync(target))
                Console.WriteLine($"{XboxSocial.Ago(now - m.At),-9} {(m.SenderXuid == messaging.MyXuid ? "You" : contacts.Get(m.SenderXuid).Name),-16} {(m.IsInvite ? $"[invite: {m.InviteGame}] " : "")}{m.Text}");
            break;
        }
        case "hdr-test":
        {
            // Plays an HEVC file (Annex B with access unit delimiters, e.g. made by libx265 with aud=1) through the real
            // decoder and renderer with HDR on, at 30 fps:  hdr-test clip.hevc [--sdr] [--windowed] [--screenshot-to f.png]
            // --sdr: show it as an SDR stream (HdrContent off), to compare. The screenshot is the tone-mapped SDR version.
            var file = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--")) ?? throw new ArgumentException("hdr-test <file.hevc>");
            string? Opt(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            var data = File.ReadAllBytes(file);
            var units = new List<AccessUnit>();
            var starts = new List<int>();
            for (int k = 0; k + 4 < data.Length; k++)
                if (data[k] == 0 && data[k + 1] == 0 && data[k + 2] == 1 && (data[k + 3] >> 1 & 0x3F) == 35) starts.Add(k);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double Now() => sw.Elapsed.TotalMilliseconds;
            for (int k = 0; k < starts.Count; k++)
            {
                var au = data[starts[k]..(k + 1 < starts.Count ? starts[k + 1] : data.Length)];
                bool key = false;
                for (int q = 0; q + 3 < au.Length; q++) if (au[q] == 0 && au[q + 1] == 0 && au[q + 2] == 1 && (au[q + 3] >> 1 & 0x3F) is >= 16 and <= 23) { key = true; break; }
                units.Add(new AccessUnit(au, (uint)(k * 3000), key, 0));
            }
            var mailbox = new FrameMailbox();
            using var window = new VideoWindow(mailbox, Now, new VideoWindowOptions { Title = "Vexel HDR test", Fullscreen = !args.Contains("--windowed"), Width = 1280, Height = 720 });
            window.HdrContent = !args.Contains("--sdr");
            using var dec = VideoDecoder.Create(true, window.D3D11Device, VideoCodec.Hevc);
            Console.WriteLine($"{units.Count} frames. Decoder: {dec.Backend}. Renderer: {window.RendererName}. HDR content: {window.HdrContent}, can show HDR: {window.CanShowHdr}");
            string? shotTo = Opt("--screenshot-to");
            bool shot = false; int shown = 0; double next = Now();
            foreach (var au in units.Concat(units).Concat(units))
            {
                while (Now() < next) window.PumpOnce(1);
                next += 1000.0 / 30;
                var pic = dec.Decode(au);
                if (pic is not null) { mailbox.Post(pic); shown++; }
                window.PumpOnce(0);
                if (shotTo is not null && !shot && shown > 20)
                {
                    shot = true;
                    window.RequestScreenshot((px, w, h) => { Screenshots.SaveTo(px, w, h, shotTo); Console.WriteLine($"Screenshot: {shotTo} ({w}x{h})"); });
                }
                if (window.QuitRequested) break;
            }
            for (int k = 0; k < 30; k++) window.PumpOnce(10);
            Console.WriteLine($"Shown {shown} pictures; decoder errors {dec.Errors}.\n{window.RenderSummary}");
            break;
        }
        case "video-test":
        {
            // Plays an H.264 file (or a built-in test pattern) through the real receive path:
            // RTP packets -> frame assembler -> decoder -> window, paced at 60 fps. No console needed.
            string[] valued = ["--size", "--clarity", "--enhance", "--overlay", "--together", "--pattern", "--color-filter", "--color-strength", "--screenshot-to", "--seconds"];
            var file = args.Skip(1).Where((a, k) => !a.StartsWith("--") && !valued.Contains(args[k])).FirstOrDefault();
            string? Opt(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
            int testFrames = Opt("--seconds") is { } ts0 ? (int)(double.Parse(ts0, System.Globalization.CultureInfo.InvariantCulture) * 60) : 600;
            var stream = file is not null ? File.ReadAllBytes(file)
                : Opt("--pattern") is "colours" or "colors" ? TestPattern.ColourPatches(testFrames)
                : TestPattern.Stream(80, 45, testFrames, 60); // 1280x720, 10 s
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double Now() => sw.Elapsed.TotalMilliseconds;
            var mailbox = new FrameMailbox();
            // --size WxH: window size (points), e.g. 960x540 on a 2x Mac screen = a 1920x1080 picture (the Ally's screen).
            var size = args.SkipWhile(a => a != "--size").Skip(1).FirstOrDefault()?.Split('x') is [var sw0, var sh0] ? (W: int.Parse(sw0), H: int.Parse(sh0)) : (W: 1280, H: 720);
            using var window = new VideoWindow(mailbox, Now, new VideoWindowOptions { Title = "XStream video test", Fullscreen = !args.Contains("--windowed"), VSync = args.Contains("--vsync"), StartHidden = args.Contains("--hidden"), Width = size.W, Height = size.H });
            // --clarity 0-3: Clarity boost level.
            if (args.SkipWhile(a => a != "--clarity").Skip(1).FirstOrDefault() is { } cl) window.Sharpen = int.Parse(cl);
            // --enhance 0|1: edge-aware upscaling when the picture is enlarged (on by default).
            if (args.SkipWhile(a => a != "--enhance").Skip(1).FirstOrDefault() is { } en) window.Enhance = en != "0";
            // --color-filter off|deuteranopia|protanopia|tritanopia (or d/p/t), --color-strength 0-1: the colour-blind filter.
            if (Opt("--color-filter") is { } cf)
                window.ColorFilter = cf.ToLowerInvariant() switch
                {
                    "d" or "deutan" or "deuteranopia" => ColorFilter.Deuteranopia, "p" or "protan" or "protanopia" => ColorFilter.Protanopia,
                    "t" or "tritan" or "tritanopia" => ColorFilter.Tritanopia, _ => ColorFilter.Off,
                };
            if (Opt("--color-strength") is { } cs) window.ColorFilterStrength = double.Parse(cs, System.Globalization.CultureInfo.InvariantCulture);
            if (window.ColorFilter != ColorFilter.Off) Console.WriteLine($"Colour filter: {window.ColorFilter} at {window.ColorFilterStrength:P0}");
            // --mini: start as the mini player. F8 toggles it (without --overlay; with it the stream menu's F8 does).
            if (args.Contains("--mini")) window.FirstPicture += () => window.SetMiniPlayer(true);
            // --overlay stats|detailed|menu|mini|together|achievements: draw the stream overlay with made-up numbers (checks its layout).
            // achievements: the Game tab's Achievements panel with a made-up game part way through.
            // together (with --together host): the Play together panel with pretend friends, one talking, one muted.
            // menu:<tab> opens on that tab (menu:picture, menu:sound, menu:stream); add :bottom to select Disconnect.
            StreamOverlay? demoOverlay = null;
            var rnd = new Random(1);
            if (args.SkipWhile(a => a != "--overlay").Skip(1).FirstOrDefault() is { } ov)
            {
                var ovParts = ov.Split(':');
                ov = ovParts[0];
                var demo = AppSettings.Load() with { ShowStatsHud = ov is not ("menu" or "mini" or "together" or "achievements" or "messages" or "touch"), StatsDetailed = ov == "detailed" };
                // --together host|guest: the Play together host's menu, or a guest's shorter one.
                var together = Opt("--together") switch { "host" => TogetherMode.Host, "guest" => TogetherMode.Guest, _ => TogetherMode.None };
                bool guest = together == TogetherMode.Guest;
                demoOverlay = new StreamOverlay("Xbox Series X", demo, false, consoleControl: !guest, clips: !guest, together: together, achievements: !guest);
                if (!guest)
                {
                    demoOverlay.LoadIcon = AchievementsDemo.Icon;
                    demoOverlay.SetAchievements(AchievementsDemo.Panel());
                    if (ov == "achievements") demoOverlay.OpenAchievementsPanel();
                }
                demoOverlay.SetRoute("Home network");
                window.Overlay = demoOverlay;
                window.KeyDown = demoOverlay.OnKey;
                if (ov == "menu")
                {
                    // Through the real keys: Esc opens, E steps to the tab, Down walks to the bottom row.
                    demoOverlay.OnKey(0x1B);
                    if (ovParts.Skip(1).FirstOrDefault(p => p != "bottom") is { } want)
                        for (int t = 0; t < demoOverlay.MenuTabs.Count && !demoOverlay.MenuTab.StartsWith(want, StringComparison.OrdinalIgnoreCase); t++)
                            demoOverlay.OnKey('e');
                    if (ovParts.Contains("bottom"))
                        for (int d = 0; d < 20; d++) demoOverlay.OnKey(0x40000051);
                }
                // Sample connection tips and a muted mic, to check how they're drawn.
                demoOverlay.SetTips(XStream.Core.Diagnostics.ConnectionCheck.Analyze(
                    Enumerable.Range(0, 20).Select(_ => new XStream.Core.Diagnostics.CheckSample(22, 50, 2.5, 9, 16)).ToList(),
                    new XStream.Core.Diagnostics.LocalLink { Kind = "Wi-Fi", BandGHz = 2.4, SignalPct = 60 }, false, "Home network", 0));
                demoOverlay.SetMic(true, together == TogetherMode.None, false, false);
                // Play together: pretend friends (Sam talking, Jordan muted by you), and who's talking over the game.
                if (together == TogetherMode.Host)
                {
                    demoOverlay.SetTogether(new TogetherPanel
                    {
                        Sharing = true, Invite = "VX1-06FW5V588ZF27SQFC2S7311GYW9HMWDV4PT0PXBQEJZ4ZERKH6PF4G1V3XT04060N123VJ270HZG0001S13R6E0",
                        Guests = [new(1, "Sam", 23, 0.2, 14_800, "203.0.113.5:50123"), new(2, "Jordan", 41, 0.0, 14_700, "198.51.100.9:61002")],
                        CapMbps = 15, MaxMbps = 15, VoiceOn = true,
                        Voices = new Dictionary<int, VoicePeer> { [1] = new(Talking: true, Muted: false, Volume: 100), [2] = new(Talking: false, Muted: true, Volume: 75) },
                    });
                    demoOverlay.SetTalking(["Sam"]);
                    if (ov == "together") demoOverlay.OpenTogetherPanel();
                }
                else if (guest)
                {
                    demoOverlay.SetConsoleName("Alex");
                    demoOverlay.SetGuestMeta("You're Player 2 · Forza Horizon 5");
                    demoOverlay.SetTalking(["Alex", "Jordan"]);
                }
                // --overlay messages[:thread|:toast|:reply]: the Messages panel with pretend friends, one conversation open,
                // a new message popping up over the game, or the typing bar replying to Sam.
                if (ov == "messages")
                {
                    var t0 = DateTimeOffset.UtcNow;
                    demoOverlay.SetMessages(new MessagesPanel
                    {
                        Invites = [new("i1", "3", "Jordan", "Halo Infinite", t0.AddMinutes(-3))],
                        Threads =
                        [
                            new("1", "Sam", "you on tonight?", t0.AddMinutes(-1), Unread: true, Favourite: true),
                            new("3", "Jordan", "Jordan invited you to Halo Infinite", t0.AddMinutes(-3), Unread: true),
                            new("2", "Alex", "You: GG, same time tomorrow 👍", t0.AddHours(-2), Unread: false),
                            new("4", "Riley", "That boss took me 40 tries", t0.AddDays(-1), Unread: false, Favourite: true),
                            new("5", "Casey", "Sent a picture", t0.AddDays(-3), Unread: false),
                        ],
                    });
                    demoOverlay.SetConversation("1", [
                        new("Did you finish the raid?", false, t0.AddHours(-20)),
                        new("Nearly, the last boss is brutal", true, t0.AddHours(-19)),
                        new("Ha, I'll help. Bring the rocket launcher 🚀", false, t0.AddHours(-19)),
                        new("you on tonight?", false, t0.AddMinutes(-1)),
                    ]);
                    string sub = ovParts.Skip(1).FirstOrDefault() ?? "";
                    if (sub == "toast") demoOverlay.ShowMessageToast("Sam", "you on tonight?", 60_000);
                    else if (sub == "reply") { demoOverlay.StartReply("1", "Sam"); demoOverlay.OnText("Give me 10 minutes, finishing a race"); }
                    else
                    {
                        demoOverlay.OpenMessagesPanel(sub == "thread" ? "1" : null);
                        if (sub == "thread") demoOverlay.OnKey(0x4000004F); // Right: "Can't talk, in a game" picked
                        else demoOverlay.OnKey(0x40000051); // Down: Sam's conversation picked
                    }
                }
                // touch: the on-screen controls, always on, with three pretend fingers (left stick up and right, A, RT).
                if (ov == "touch")
                {
                    var touch = new TouchControls(TouchControlsMode.Always, demo.TouchSize, demo.TouchOpacity);
                    demoOverlay.AttachTouch(touch, window);
                    demoOverlay.SetMic(false, false, false, false);
                    var layout = TouchControls.Layout(touch.Size);
                    var ls = layout.First(k => k.Kind == TouchKind.Stick && k.Stick == 0);
                    var a = layout.First(k => k.Label == "A");
                    var rt = layout.First(k => k.Label == "RT");
                    touch.OnTouch(TouchPhase.Down, 1, ls.X, ls.Y);
                    touch.OnTouch(TouchPhase.Move, 1, ls.X + ls.R * 0.55f, ls.Y - ls.R * 0.65f);
                    touch.OnTouch(TouchPhase.Down, 2, a.X, a.Y);
                    touch.OnTouch(TouchPhase.Down, 3, rt.X, rt.Y);
                    GamepadState last = default;
                    var touchPump = new InputPump(new NoPads(), new InputOptions { Touch = touch }, f =>
                    {
                        if (f[0] == last) return;
                        last = f[0];
                        var t = f[0];
                        Console.WriteLine($"touch  buttons {t.Buttons,-30} L ({t.LeftX,5:F2},{t.LeftY,5:F2})  R ({t.RightX,5:F2},{t.RightY,5:F2})  LT {t.LeftTrigger:F0} RT {t.RightTrigger:F0}");
                    });
                    touchPump.Start();
                }
                // --live: as if live on Twitch for 12 minutes (the LIVE pill and the Go live item's status).
                if (args.Contains("--live"))
                    demoOverlay.SetLive(new XStream.Core.Live.LiveStatus { State = XStream.Core.Live.LiveState.Live, Elapsed = TimeSpan.FromSeconds(754), Mbps = 5.9 });
            }
            if (demoOverlay is null)
                window.KeyDown = sym => { if (sym != 0x40000041) return false; window.SetMiniPlayer(!window.IsMiniPlayer); Console.WriteLine(window.IsMiniPlayer ? "Mini player" : "Normal size"); return true; };
            window.FirstPicture += () => Console.WriteLine($"First picture shown after {Now():F0} ms (window {(args.Contains("--hidden") ? "was hidden until now" : "was already visible")})");
            var buffer = new PlayoutBuffer<AccessUnit> { TargetDelayMs = 0 };
            using var pipe = new VideoPipeline(buffer, new H264Decoder(!args.Contains("--software")), mailbox, Now);
            Console.WriteLine($"Decoder: {pipe.Decoder.Backend} ({H264Decoder.LibVersion}). Renderer: {window.RendererName}. Esc to quit.");
            pipe.Start();
            // --kbm: keyboard and mouse drive a virtual controller (your settings' keys and sensitivity, mode On); the pad
            // is printed when it changes, nothing is sent anywhere. Click to capture; F1 toggles a pretend menu (frees the mouse).
            InputPump? kbmPump = null;
            if (args.Contains("--kbm"))
            {
                var settings = AppSettings.Load();
                var kbm = KeyboardMouseInput.FromSettings(settings);
                kbm.Mode = KeyboardMouseMode.On;
                bool menu = false;
                kbm.Blocked = () => menu || window.IsMiniPlayer;
                kbm.Hint += () => Console.WriteLine("Keyboard & mouse ready: click the window to capture. F1 toggles a pretend menu, Esc quits.");
                window.Input = kbm;
                var miniKey = window.KeyDown;
                window.KeyDown = sym => { if (sym == 0x4000003A) { menu = !menu; Console.WriteLine(menu ? "menu open (mouse freed)" : "menu closed"); return true; } return miniKey?.Invoke(sym) ?? false; };
                GamepadState lastPad = default; double lastPrintMs = 0;
                var none = new NoPads();
                kbmPump = new InputPump(none, new InputOptions { KeyboardMouse = kbm }, f =>
                {
                    var s = f[0];
                    if (s == lastPad || Now() - lastPrintMs < 50) return;
                    lastPad = s; lastPrintMs = Now();
                    Console.WriteLine($"{(kbm.Captured ? "captured" : "free    ")}  buttons {s.Buttons,-30} L ({s.LeftX,5:F2},{s.LeftY,5:F2})  R ({s.RightX,5:F2},{s.RightY,5:F2})  LT {s.LeftTrigger:F0} RT {s.RightTrigger:F0}");
                });
                kbmPump.Start();
            }
            using var _kbmStop = kbmPump;
            var packets = H264Packetizer.Packetize(H264Packetizer.AccessUnits(stream)).ToList();
            var depack = new H264Depacketizer();
            int i = 0; double next = Now(), lastPrint = Now();
            string? shotTo = Opt("--screenshot-to");
            bool shot = !args.Contains("--screenshot") && shotTo is null; // --screenshot: save one picture after 2 s, then quit
            while (!window.QuitRequested && (i < packets.Count || Now() < next + 200))
            {
                // --overlay mini: press F8 after 2 s (the real menu path), screenshot while its message shows.
                bool miniDemo = args.SkipWhile(a => a != "--overlay").Skip(1).FirstOrDefault() == "mini";
                if (miniDemo && !window.IsMiniPlayer && Now() > 2000 && Now() < 2100) demoOverlay?.OnKey(0x40000041);
                if (!shot && Now() > (demoOverlay is null ? 2000 : miniDemo ? 3500 : 9000))
                {
                    shot = true;
                    window.RequestScreenshot((px, w, h) =>
                    {
                        if (demoOverlay is not null && w * StreamOverlay.CanvasHeight == h * StreamOverlay.CanvasWidth && StreamOverlay.CanvasWidth % w == 0)
                        {
                            // The screenshot is the picture only: blend the overlay on top so its layout can be checked
                            // (averaged down when the window is smaller than the overlay's canvas, as in the mini player).
                            int cw = StreamOverlay.CanvasWidth, k = cw / w;
                            var ovl = new byte[cw * StreamOverlay.CanvasHeight * 4];
                            demoOverlay.Render(ovl, cw * 4);
                            for (int y = 0; y < h; y++)
                                for (int x = 0; x < w; x++)
                                {
                                    double[] sum = new double[4];
                                    for (int dy = 0; dy < k; dy++)
                                        for (int dx = 0; dx < k; dx++)
                                        {
                                            int o = ((y * k + dy) * cw + x * k + dx) * 4;
                                            double a0 = ovl[o + 3] / 255.0;
                                            for (int ch = 0; ch < 3; ch++) sum[ch] += ovl[o + ch] * a0;
                                            sum[3] += a0;
                                        }
                                    int q = (y * w + x) * 4;
                                    double al = sum[3] / (k * k);
                                    for (int ch = 0; ch < 3; ch++) px[q + ch] = (byte)Math.Round(sum[ch] / (k * k) + px[q + ch] * (1 - al));
                                }
                        }
                        if (shotTo is not null) Screenshots.SaveTo(px, w, h, shotTo);
                        Console.WriteLine($"Screenshot {w}x{h}: {shotTo ?? Screenshots.Save(px, w, h, "video test")}");
                        Environment.Exit(0);
                    });
                }
                if (i < packets.Count && Now() >= next)
                {
                    uint ts = packets[i].Timestamp;
                    for (; i < packets.Count && packets[i].Timestamp == ts; i++)
                        foreach (var au in depack.Push(packets[i].Seq, packets[i].Timestamp, packets[i].Marker, packets[i].Payload, Now()))
                        { buffer.Enqueue(au, au.RtpTimestamp, Now()); pipe.Notify(); }
                    next += 1000.0 / 60;
                }
                window.PumpOnce(1);
                demoOverlay?.Apply(window); // window changes the overlay asks for (F8 mini player, F11)
                if (Now() - lastPrint >= 1000)
                {
                    lastPrint = Now();
                    var d = window.TakeStats();
                    demoOverlay?.UpdateStats(new LiveStats
                    {
                        Mbps = 38 + rnd.NextDouble() * 8, CapMbps = 50, PingMs = 4 + rnd.NextDouble(), JitterMs = 0.8, LossPct = 0.1, BufferMs = 12,
                        Fps = d.Fps, NetToScreenP50Ms = d.ArrivalToPresentP50Ms + 6, NetToScreenP99Ms = d.ArrivalToPresentP99Ms + 9, DecodeMs = pipe.DecodeP50Ms,
                        Link = "Connected", Pads = 1, PadHz = 250, PadP99Us = 300, AudioQueuedMs = 38,
                    }, window.VideoSize);
                    Console.WriteLine($"{d.Fps,3:F0} fps  network->screen p50 {d.ArrivalToPresentP50Ms:F2} ms  p99 {d.ArrivalToPresentP99Ms:F2} ms  decode p50 {pipe.DecodeP50Ms:F2} ms  dropped-for-latency {d.Dropped}");
                }
            }
            break;
        }
        case "pad":
        {
            using var backend = GamepadBackends.CreateDefault();
            Console.WriteLine($"Controller backend: {backend.Name}. Press A to test rumble. Ctrl+C to quit.");
            bool aDown = false;
            GamepadState[] last = Array.Empty<GamepadState>();
            var pump = new InputPump(backend, new InputOptions(), frame =>
            {
                last = frame;
                bool a = frame.Length > 0 && (frame[0].Buttons & GamepadButtons.A) != 0;
                if (a && !aDown) backend.Rumble(frame[0].Index, 0.6f, 0.6f, 0.4f, 0.4f, 200);
                aDown = a;
            }, (i, added) => Console.WriteLine($"\nController {i} {(added ? "connected" : "disconnected")}"));
            pump.Start();
            var quit = new ManualResetEventSlim();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
            while (!quit.Wait(250))
            {
                var st = pump.Stats();
                pump.ResetWindow();
                var f = last.Length > 0 ? last[0] : default;
                Console.Write($"\r{st.PadsConnected} pad(s)  poll {st.PollHzActual,5:F0} Hz (worst gap {st.WorstPollGapMs,4:F1} ms)  " +
                              $"change->send p50 {st.DetectToSendP50Us,4:F0} us p99 {st.DetectToSendP99Us,4:F0} us  " +
                              $"L({f.LeftX,5:F2},{f.LeftY,5:F2}) R({f.RightX,5:F2},{f.RightY,5:F2}) LT {f.LeftTrigger:F2} RT {f.RightTrigger:F2}  {f.Buttons,-30}");
            }
            pump.Stop();
            Console.WriteLine();
            break;
        }
        case "report":
        {
            string? file = args.Length > 1 ? args[1]
                : Directory.Exists(AppPaths.Logs) ? Directory.GetFiles(AppPaths.Logs, "*.csv").OrderBy(f => f).LastOrDefault() : null;
            if (file is null) { Console.WriteLine("No session logs yet."); break; }
            PrintSummary(SessionSummary.FromCsv(file), file);
            break;
        }
        default:
            Console.WriteLine("xstream login | consoles | ps discover|register|wake|stream|standby | games [console] | launch <console> <productId> | play <serverId> [competitive|balanced|smooth] [maxMbps] [--windowed|--headless|--software|--vsync] | report [file.csv] | pad | video-test [file.h264]");
            break;
    }
}
catch (XboxApiException ex)
{
    Console.Error.WriteLine("Xbox API error: " + ex.Message);
    return 1;
}
return 0;

static void PrintSummary(SessionSummary s, string file)
{
    Console.WriteLine();
    Console.WriteLine($"Session: {Path.GetFileName(file)}  ({s.Minutes:F1} min, {s.Profile})");
    Console.WriteLine($"  Freezes (250 ms+):  {s.Freezes}  ({s.FreezesPerHour:F1} per hour)");
    Console.WriteLine($"  Frozen time:        {s.FrozenSec:F1} s  ({s.FrozenPct:F2}% of the session)");
    Console.WriteLine($"  Reconnects:         {s.Reconnects}{(s.Failed ? "  - session FAILED" : "")}");
    Console.WriteLine($"  Average bitrate:    {s.AvgMbps:F1} Mbps");
    Console.WriteLine($"  Ping (median):      {s.MedianRttMs:F0} ms");
    Console.WriteLine($"  Packet loss:        {s.AvgLossPct:F2}%  ({s.NacksRecovered} packets recovered by resend, {s.FramesLost} frames lost)");
    Console.WriteLine($"  Console follows bitrate caps: {s.Caps}   REMB: {s.RembNegotiated}   NACK: {s.NackNegotiated}");
    if (s.InputPollHz > 0)
        Console.WriteLine($"  Controller:         read {s.InputPollHz:F0}x/s, change->send p50 {s.InputP50Us:F0} us, p99 {s.InputP99Us:F0} us, worst read gap {s.InputWorstGapMs:F1} ms");
    foreach (var (v, pct) in s.VerdictPct.OrderByDescending(kv => kv.Value)) Console.WriteLine($"    {pct,5:F1}%  {v}");
    Console.WriteLine("  Paste these into the test bench's session log, or upload the .csv there.");
}

/// <summary>video-test --kbm: no real controllers (keyboard and mouse are the only pad).</summary>
sealed class NoPads : IGamepadBackend
{
    public string Name => "none";
    public int MaxPads => 4;
    public void Poll(Span<GamepadState> states, Span<bool> connected) => connected.Clear();
    public void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs) { }
    public void Dispose() { }
}

