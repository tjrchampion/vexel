using XStream.Core.Handheld;
using XStream.Core.Local;

/// <summary>
/// Handheld quick settings: recognising each handheld from its firmware names, the bytes sent to ASUS's driver,
/// RyzenAdj's arguments, per-game profiles, which installed game is running, and the ROG Ally's menu button reports.
/// </summary>
static class HandheldTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static HandheldDevice? Id(string vendor, string product, string board = "", string version = "", CpuMaker cpu = CpuMaker.Amd) =>
        HandheldDevice.Identify(new DmiInfo(vendor, product, board, version, cpu));

    public static IEnumerable<(string, Action)> All =>
    [
        ("Handheld button: only Armoury Crate's services are paused, and put back with the start type they had", () =>
        {
            True(MakerServices.IsMakerService("ArmouryCrateService") && MakerServices.IsMakerService("ArmouryCrateControlInterface"), "Armoury Crate's");
            True(!MakerServices.IsMakerService("WSearch") && !MakerServices.IsMakerService("ArmouryCrate x") && !MakerServices.IsMakerService("ArmouryCrate&calc"), "nothing else");
            var ran = new List<string>();
            string? Run(string f, IEnumerable<string> a) { ran.Add(f + " " + string.Join(' ', a)); return null; }
            Eq(null, MakerServices.Do(["maker-service-pause", "ArmouryCrateService"], Run));
            Eq("sc.exe config ArmouryCrateService start= demand|sc.exe stop ArmouryCrateService", string.Join('|', ran));
            ran.Clear();
            Eq(null, MakerServices.Do(["maker-service-restore", "ArmouryCrateService", "2", "1"], Run));
            Eq("sc.exe config ArmouryCrateService start= delayed-auto|sc.exe start ArmouryCrateService", string.Join('|', ran));
            ran.Clear();
            Eq(null, MakerServices.Do(["maker-service-restore", "ArmouryCrateService", "4", "0"], Run));
            Eq("sc.exe config ArmouryCrateService start= disabled", string.Join('|', ran)); // disabled before: left stopped
            Eq("not a service Vexel pauses", MakerServices.Do(["maker-service-pause", "WSearch"], Run));
            Eq("bad command", MakerServices.Do(["maker-service-restore", "ArmouryCrateService", "1", "0"], Run));
            // Already stopped (1062) or already running (1056) is fine.
            Eq(null, MakerServices.Do(["maker-service-pause", "ArmouryCrateService"], (f, a) => a.First() == "stop" ? "FAILED 1062: not started" : null));
        }),
        ("Handhelds: each one is recognised from its firmware names, desktops and laptops aren't", () =>
        {
            Eq("Steam Deck", Id("Valve", "Jupiter", "Jupiter")?.Name);
            Eq("Steam Deck OLED", Id("Valve", "Galileo", "Galileo")?.Name);
            Eq(15, Id("Valve", "Jupiter", "Jupiter")?.MaxWatts);
            Eq("ROG Ally", Id("ASUSTeK COMPUTER INC.", "ROG Ally RC71L_RC71L", "RC71L")?.Name);
            Eq("ROG Ally X", Id("ASUSTeK COMPUTER INC.", "ROG Ally X RC72LA_RC72LA", "RC72LA")?.Name);
            Eq("ROG Xbox Ally X", Id("ASUSTeK COMPUTER INC.", "ROG Xbox Ally X RC73XA", "RC73XA")?.Name);
            Eq("ROG Xbox Ally", Id("ASUSTeK COMPUTER INC.", "ROG Xbox Ally RC73YA", "RC73YA")?.Name);
            Eq(HandheldMaker.Asus, Id("ASUSTeK COMPUTER INC.", "ROG Ally RC71L_RC71L", "RC71L")?.Maker);
            Eq("Legion Go", Id("LENOVO", "83E1", "LNVNB161216", "Legion Go 8APU1")?.Name);
            Eq("Legion Go S", Id("LENOVO", "83L3", "LNVNB161216", "Legion Go S 8ARP1")?.Name);
            Eq("Legion Go 2", Id("LENOVO", "83N0", "", "Legion Go 2 8AHP2")?.Name);
            Eq(CpuMaker.Intel, Id("Micro-Star International Co., Ltd.", "Claw A1M", "MS-1T41", cpu: CpuMaker.Intel)?.Cpu);
            Eq("MSI Claw 8", Id("Micro-Star International Co., Ltd.", "Claw 8 AI+ A2VM", "MS-1T52", cpu: CpuMaker.Intel)?.Name);
            Eq(HandheldMaker.AyaNeo, Id("AYANEO", "AYANEO 2S")?.Maker);
            Eq("GPD Win 4", Id("GPD", "G1618-04")?.Name);
            Eq(HandheldMaker.OneXPlayer, Id("ONE-NETBOOK", "ONEXPLAYER X1 A")?.Maker);
            Eq("Zotac Zone", Id("ZOTAC", "G0A1W")?.Name);
            Eq(HandheldMaker.Ayn, Id("ayn", "Loki Max")?.Maker);
            Eq(null, Id("ASUSTeK COMPUTER INC.", "ROG Zephyrus G14 GA403UV", "GA403UV"));
            Eq(null, Id("LENOVO", "21K5", "", "ThinkPad X1 Carbon Gen 12"));
            Eq(null, Id("Micro-Star International Co., Ltd.", "MS-7D75", "MAG B650 TOMAHAWK"));
            Eq(null, Id("", "", "", "", CpuMaker.Apple));
        }),
        ("ASUS driver: method DEVS, 8 bytes of arguments, then the device id and watts (little-endian)", () =>
        {
            var b = AsusAcpiLimit.Command(AsusAcpiLimit.Spl, 15);
            Eq("44-45-56-53-08-00-00-00-A3-00-12-00-0F-00-00-00", BitConverter.ToString(b));
            Eq(0x001200A0u, AsusAcpiLimit.Sppt);
            Eq(0x001200C1u, AsusAcpiLimit.Fppt);
        }),
        ("RyzenAdj: sustained, slow and fast limits in milliwatts", () =>
        {
            Eq("--stapm-limit=12000 --slow-limit=12000 --fast-limit=12000", string.Join(' ', RyzenAdj.Args(12)));
        }),
        ("Power limit text in watts; Windows' power mode is the performance mode (any PC, no watts)", () =>
        {
            Eq("15 W", new NoLimit("x").Describe(15));
            var mode = new WindowsPowerMode();
            True(mode.HasModes && !mode.CanMaxFan && !mode.ModeReplacesLimit, "modes, no fan");
            Eq("Performance", XStream.Core.Handheld.Performance.ModeNames[2]);
        }),
        ("Profiles: a change while a game is on is saved to that game; the default fills the rest; reset forgets it", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-power-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var p = new PowerProfiles(file);
                p.Save(null, null, power: 15, brightness: 70);
                p.Save("local:steam:1", "Hades II", power: 9);
                Eq(9, p.Effective("local:steam:1").Power);
                Eq(70, p.Effective("local:steam:1").Brightness); // not changed for the game: the default's
                Eq(15, p.Effective("local:steam:2").Power);
                Eq(15, p.Effective(null).Power);
                p.Save("local:steam:1", null, brightness: 40);
                var again = new PowerProfiles(file); // saved to disk
                Eq("Hades II", again.For("local:steam:1")?.Title);
                Eq(9, again.For("local:steam:1")?.Power);
                Eq(40, again.For("local:steam:1")?.Brightness);
                again.Reset("local:steam:1");
                Eq(null, new PowerProfiles(file).For("local:steam:1"));
                Eq(15, new PowerProfiles(file).Default.Power);
            }
            finally { File.Delete(file); }
        }),
        ("Profiles: a damaged file starts again", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-power-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(file, "{ not json");
            try { Eq(null, new PowerProfiles(file).Default.Power); }
            finally { File.Delete(file); }
        }),
        ("Running game: a program inside a game's install folder (not one that only shares the start of its name)", () =>
        {
            bool win = OperatingSystem.IsWindows();
            string root = win ? @"C:\Games\" : "/games/";
            var hades = new InstalledGame("steam:1", "Hades", LocalStore.Steam, LocalLaunch.Link("steam://rungameid/1"), InstallDir: root + "Hades");
            var hades2 = new InstalledGame("steam:2", "Hades II", LocalStore.Steam, LocalLaunch.Link("steam://rungameid/2"), InstallDir: root + "Hades II");
            var none = new InstalledGame("app:x", "X", LocalStore.App, new LocalLaunch(File: "x"));
            var r = RunningGames.Match([hades, hades2, none], [(10, root + "Other/other.exe"), (42, root + "Hades II" + (win ? @"\Hades2.exe" : "/Hades2"))]);
            Eq("steam:2", r?.Game.Id);
            Eq(42, r?.ProcessId);
            Eq(null, RunningGames.Match([hades, hades2], [(1, root + "HadesTools/run")]));
        }),
        ("Running game: a Proton game's Windows path matches its Linux install folder", () =>
        {
            if (!OperatingSystem.IsLinux()) return;
            var g = new InstalledGame("steam:3", "Celeste", LocalStore.Steam, LocalLaunch.Link("steam://rungameid/3"), InstallDir: "/home/deck/.local/share/Steam/steamapps/common/Celeste");
            Eq("steam:3", RunningGames.Match([g], [(7, @"Z:\home\deck\.local\share\Steam\steamapps\common\Celeste\Celeste.exe")])?.Game.Id);
        }),
        ("Steam: a manifest's installdir becomes the game's install folder", () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "vexel-hh-" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "steamapps"));
                File.WriteAllText(Path.Combine(root, "steamapps", "appmanifest_9.acf"),
                    "\"AppState\" { \"appid\" \"9\" \"name\" \"Nine\" \"StateFlags\" \"4\" \"installdir\" \"Nine Game\" }");
                var g = SteamLibrary.Scan([root]).Single();
                Eq(Path.Combine(root, "steamapps", "common", "Nine Game"), g.InstallDir);
            }
            finally { Directory.Delete(root, true); }
        }),
        ("Xbox app games: the publisher id, the .GamingRoot folders, and a MicrosoftGame.config", () =>
        {
            Eq("8wekyb3d8bbwe", XStream.Core.Local.XboxAppLibrary.PublisherId("CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US"));
            var root = new List<byte> { (byte)'R', (byte)'G', (byte)'B', (byte)'X', 2, 0, 0, 0 };
            root.AddRange(System.Text.Encoding.Unicode.GetBytes("XboxGames\0Games\\Xbox\0"));
            Eq("XboxGames|Games\\Xbox", string.Join('|', XStream.Core.Local.XboxAppLibrary.GamingRoot([.. root])));
            Eq(0, XStream.Core.Local.XboxAppLibrary.GamingRoot([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]).Count);

            var dir = Path.Combine(Path.GetTempPath(), "vexel-xbox-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "SplashScreen.png"), "x");
                const string xml = """
                    <?xml version="1.0" encoding="utf-8"?>
                    <Game configVersion="1">
                      <Identity Name="Contoso.SpaceGame" Publisher="CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US" Version="1.0.0.0" />
                      <ExecutableList><Executable Name="SpaceGame.exe" Id="Game" /></ExecutableList>
                      <ShellVisuals DefaultDisplayName="Space Game" SplashScreenImage="SplashScreen.png" StoreLogo="Missing.png" />
                    </Game>
                    """;
                var g = XStream.Core.Local.XboxAppLibrary.Parse(xml, dir, "Space Game Folder")!;
                Eq("xboxapp:Contoso.SpaceGame", g.Id);
                Eq("Space Game", g.Title);
                Eq(XStream.Core.Local.LocalStore.Xbox, g.Store);
                Eq(@"shell:AppsFolder\Contoso.SpaceGame_8wekyb3d8bbwe!Game", g.Launch.Args![0]);
                Eq(Path.Combine(dir, "SplashScreen.png"), g.HeroPath);
                Eq<string?>(null, g.ArtPath); // missing files aren't used
                // A name kept in the package's resources: the folder's name instead.
                Eq("Space Game Folder", XStream.Core.Local.XboxAppLibrary.Parse(xml.Replace("Space Game\"", "ms-resource:Title\""), dir, "Space Game Folder")!.Title);
                // Scanned from an XboxGames folder.
                var games = Path.Combine(dir, "XboxGames");
                Directory.CreateDirectory(Path.Combine(games, "Space Game", "Content"));
                File.WriteAllText(Path.Combine(games, "Space Game", "Content", "MicrosoftGame.config"), xml);
                Directory.CreateDirectory(Path.Combine(games, "Not a game"));
                Eq("Space Game", XStream.Core.Local.XboxAppLibrary.Scan([games]).Single().Title);
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("ROG Ally buttons: report 0x5A with Armoury Crate or Command Center opens the menu; other keys don't", () =>
        {
            True(HandheldButtons.IsMenuPress([0x5A, 0x38, 0, 0]), "Armoury Crate");
            True(HandheldButtons.IsMenuPress([0x5A, 0xA6]), "Command Center");
            True(!HandheldButtons.IsMenuPress([0x5A, 0xA7]), "ROG held");
            True(!HandheldButtons.IsMenuPress([0x5A, 0x00]), "release");
            True(!HandheldButtons.IsMenuPress([0x01, 0x38]), "another report");
        }),
        ("ROG Ally buttons: a short press opens the menu after a moment; a hold never does (the app switcher is left alone)", () =>
        {
            var t = new PressTiming();
            Eq(ButtonPress.None, t.Feed(0x38, 1000));
            Eq(ButtonPress.None, t.Tick(1000 + PressTiming.ShortWaitMs - 1));
            Eq(ButtonPress.Short, t.Tick(1000 + PressTiming.ShortWaitMs));
            Eq(ButtonPress.None, t.Tick(5000)); // only once
            // Firmware that sends the short code then the hold: only the hold counts.
            Eq(ButtonPress.None, t.Feed(0x38, 6000));
            Eq(ButtonPress.Long, t.Feed(0xA7, 6200));
            Eq(ButtonPress.None, t.Tick(7000));
            Eq(ButtonPress.None, t.Feed(0xA8, 7100)); // let go
            // Just the hold.
            Eq(ButtonPress.Long, t.Feed(0xA7, 8000));
            // Command Center: straight away.
            Eq(ButtonPress.Short, t.Feed(0xA6, 9000));
            Eq(ButtonPress.Long, PressTiming.Stronger(ButtonPress.Short, ButtonPress.Long));
        }),
        ("Microphone button: buttons, combos, triggers, paddles and keys; kept as text; Vexel's own buttons refused", () =>
        {
            foreach (var t in new[] { "Paddle1", "LeftShoulder+DPadDown", "LT+RT", "Key:F13", "Paddle2+LT", "LeftThumb" })
                Eq(XStream.Core.Input.MicTrigger.Parse(t), XStream.Core.Input.MicTrigger.Parse(XStream.Core.Input.MicTrigger.Parse(t).ToText()));
            var combo = XStream.Core.Input.MicTrigger.Parse("LB+LT+Paddle2");
            var s = new XStream.Core.Xbox.GamepadState(0, XStream.Core.Xbox.GamepadButtons.LeftShoulder, 0, 0, 0, 0, 1, 0);
            True(combo.Held(s, 2) && !combo.Held(s, 1) && !combo.IsSingle, "combo");
            True(XStream.Core.Input.MicTrigger.Parse("nonsense").IsEmpty, "nonsense");
            True(XStream.Core.Input.MicTrigger.Parse("Nexus").Refused() is not null && XStream.Core.Input.MicTrigger.Parse("View+Menu").Refused() is not null && XStream.Core.Input.MicTrigger.Parse("Key:A").Refused() is not null, "refused");
            True(XStream.Core.Input.MicTrigger.Parse("Key:F13").Refused() is null && XStream.Core.Input.MicTrigger.Parse("Paddle1").Refused() is null, "allowed");
            Eq(0x7C, XStream.Core.Input.GlobalKeys.Vk(104)); Eq(0x81, XStream.Core.Input.GlobalKeys.Vk(109));
            var c = new XStream.Core.Input.MicCapture();
            var a = s with { Buttons = XStream.Core.Xbox.GamepadButtons.A, LeftTrigger = 0 };
            XStream.Core.Xbox.GamepadState none = default;
            True(c.Sample(a, 0) is null && c.Sample(none, 0) is null, "the press that started it doesn't count");
            True(c.Sample(s, 0) is null && c.Sample(s, 2) is null && c.Sample(none, 2) is null, "until it's all let go");
            Eq(combo, c.Sample(none, 0)!.Value);
        }),
        ("Back buttons: the Steam Deck's and Legion Go's reports, and the ROG Ally's setting", () =>
        {
            var deck = new byte[64]; deck[0] = 1; deck[2] = 9;
            Eq((byte)0, BackButtons.Deck(deck)!.Value);
            deck[13] = 0x06; deck[10] = 0x01; deck[9] = 0x80; // R4 and L4, R5, L5
            Eq((byte)15, BackButtons.Deck(deck)!.Value);
            deck[2] = 4; True(BackButtons.Deck(deck) is null, "another report");
            var lego = new byte[64]; lego[0] = 4; lego[1] = 0x3C; lego[2] = 0x74; lego[18] = 0x80; lego[20] = 0xA0;
            Eq((true, false, (byte)3), LegionReports.Go(lego)!.Value); // Legion L; Y1 and Y3
            lego[18] = 0x40; lego[20] = 0x44;
            Eq((false, true, (byte)12), LegionReports.Go(lego)!.Value); // Legion R; M3 and Y2
            lego[2] = 1; True(LegionReports.Go(lego) is null, "another report");
            var slim = new byte[32]; slim[0] = 1; slim[2] = 2;
            Eq((true, false, (byte)1), LegionReports.GoS(slim)!.Value);
            var tap = new TapTiming();
            Eq(ButtonPress.None, tap.Feed(0, true, 0)); Eq(ButtonPress.Short, tap.Feed(0, false, 200)); Eq(ButtonPress.None, tap.Feed(0, false, 210));
            tap.Feed(1, true, 1000); Eq(ButtonPress.None, tap.Feed(1, true, 1400)); Eq(ButtonPress.Long, tap.Feed(1, true, 1500)); Eq(ButtonPress.None, tap.Feed(1, true, 1700)); Eq(ButtonPress.None, tap.Feed(1, false, 1800));
            Eq("0F00003C2101024A200001090364010203", Convert.ToHexString(Lighting.ClawPacket("#010203", 0x0166).AsSpan(0, 17)));
            Eq((byte)0x28, BackButtons.AllyPackets(true)[0][7]); Eq((byte)0x30, BackButtons.AllyPackets(true)[0][29]);
            Eq((byte)0x8E, BackButtons.AllyPackets(false)[0][7]); Eq((byte)0x8F, BackButtons.AllyPackets(false)[0][29]);
        }),
        ("Quick settings battery: macOS's pmset output gives the charge and whether it's charging", () =>
        {
            Eq((87, false), SystemPower.ParsePmset("Now drawing from 'Battery Power'\n -InternalBattery-0 (id=1234)\t87%; discharging; 4:12 remaining present: true"));
            Eq((54, true), SystemPower.ParsePmset("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1234)\t54%; charging; 1:02 remaining present: true"));
            Eq((100, true), SystemPower.ParsePmset("Now drawing from 'AC Power'\n -InternalBattery-0 (id=1234)\t100%; charged; 0:00 remaining present: true"));
            Eq<(int, bool)?>(null, SystemPower.ParsePmset("Now drawing from 'AC Power'"));
        }),
        ("Boost: background apps are matched by their program, never by a name that only starts the same", () =>
        {
            var onedrive = XStream.Core.Boost.GameBoost.WindowsApps.First(a => a.Name == "OneDrive");
            var cc = XStream.Core.Boost.GameBoost.WindowsApps.First(a => a.Name == "Adobe Creative Cloud");
            if (OperatingSystem.IsMacOS())
            {
                var mac = XStream.Core.Boost.GameBoost.MacApps.First(a => a.Name == "OneDrive");
                True(XStream.Core.Boost.GameBoost.Is(mac, "/Applications/OneDrive.app/Contents/MacOS/OneDrive"), "Mac bundle");
                True(!XStream.Core.Boost.GameBoost.Is(mac, "/Applications/OneDrive Tools.app/Contents/MacOS/x"), "another bundle");
                return;
            }
            string od = OperatingSystem.IsWindows() ? @"C:\Users\me\AppData\Local\Microsoft\OneDrive\OneDrive.exe" : "/opt/OneDrive";
            True(XStream.Core.Boost.GameBoost.Is(onedrive, od), "OneDrive");
            True(!XStream.Core.Boost.GameBoost.Is(onedrive, od.Replace("OneDrive.exe", "OneDriveStandaloneUpdater.exe").Replace("/opt/OneDrive", "/opt/OneDriveUpdater")), "its updater");
            if (OperatingSystem.IsWindows())
                True(XStream.Core.Boost.GameBoost.Is(cc, @"C:\Program Files\Adobe\Adobe Creative Cloud\ACC\Creative Cloud.exe"), "a name with a space");
        }),
        ("Boost: never closes launchers, Discord, audio or the handheld's own software", () =>
        {
            var all = XStream.Core.Boost.GameBoost.WindowsApps.Concat(XStream.Core.Boost.GameBoost.MacApps).Concat(XStream.Core.Boost.GameBoost.LinuxApps)
                .SelectMany(a => a.Processes).Select(p => p.ToLowerInvariant()).ToList();
            foreach (var keep in new[] { "steam", "epicgameslauncher", "discord", "spotify", "armourycrate", "legionspace", "heroic", "galaxyclient", "explorer" })
                True(!all.Any(p => p.Replace(".app", "") == keep), keep + " is never closed");
        }),
        ("Running apps: an added app is found by its program's name or one of its words", () =>
        {
            var discord = new InstalledGame("added:x/Discord.lnk", "Discord", LocalStore.App, new LocalLaunch(File: "x/Discord.lnk", Shell: true));
            var chrome = new InstalledGame("added:x/Google Chrome.lnk", "Google Chrome", LocalStore.App, new LocalLaunch(File: "x/Google Chrome.lnk", Shell: true));
            var procs = new List<(int, string)> { (5, "/apps/chrome"), (9, "/apps/Discord") };
            Eq(9, RunningGames.MatchApp(discord, procs)?.ProcessId);
            Eq(5, RunningGames.MatchApp(chrome, procs)?.ProcessId);
            Eq(null, RunningGames.MatchApp(discord, [(1, "/apps/DiscordCanaryHelper")]));
        }),
        ("Start with the computer: a Mac LaunchAgent and a Linux autostart entry run Vexel in couch mode", () =>
        {
            var plist = XStream.Core.Native.StartupApp.LaunchAgent(["/usr/bin/open", "-a", "/Applications/Vexel & Co.app", "--args", "--couch"]);
            True(plist.Contains("<string>/Applications/Vexel &amp; Co.app</string>") && plist.Contains("<key>RunAtLoad</key><true/>"), "plist");
            True(plist.Contains("<string>--couch</string>"), "couch switch");
            var entry = XStream.Core.Native.StartupApp.DesktopEntry(["/opt/My Apps/vexel", "--couch"]);
            True(entry.Contains("Exec=\"/opt/My Apps/vexel\" --couch"), "quoted Exec: " + entry);
            True(XStream.Core.Native.StartupApp.Command()[^1] == "--couch", "couch last");
            True(XStream.Core.Native.StartupApp.Command("--shell")[^1] == "--shell", "shell flag");
        }),
        ("Heavy programs: Vexel itself is never offered", () =>
        {
            True(XStream.Core.Boost.HeavyApps.Find().All(h => !h.Pids.Contains(Environment.ProcessId)), "not us");
        }),
        ("Linux setup: the boot script lets this user's group write the power and backlight files", () =>
        {
            var s = LinuxPowerSetup.ScriptText(1000);
            True(s.Contains("chgrp 1000") && s.Contains("chmod g+w"), "group write");
            True(s.Contains("power1_cap") && s.Contains("ppt_") && s.Contains("intel-rapl") && s.Contains("backlight"), "every kind of file");
            True(s.Contains("platform_profile") && s.Contains("pwm1_enable"), "performance mode and fan");
        }),
        ("Performance: ASUS's thermal policy values, the full-speed fan curve and the driver's buffer", () =>
        {
            Eq(2u, AsusPerformance.PolicyFor[XStream.Core.Handheld.Performance.Quiet]);    // Silent
            Eq(0u, AsusPerformance.PolicyFor[XStream.Core.Handheld.Performance.Balanced]); // Performance
            Eq(1u, AsusPerformance.PolicyFor[XStream.Core.Handheld.Performance.Fast]);     // Turbo
            var curve = AsusPerformance.FlatCurve(100);
            Eq(16, curve.Length);
            True(curve.Take(8).SequenceEqual(new byte[] { 30, 40, 50, 60, 70, 80, 90, 100 }), "temperatures rise");
            True(curve.Skip(8).All(x => x == 100), "100% everywhere");
            var b = Asus.Buffer(0x53564544, [.. BitConverter.GetBytes(AsusPerformance.ThermalPolicy), .. BitConverter.GetBytes(1u)]);
            Eq(0x53564544u, BitConverter.ToUInt32(b, 0));
            Eq(8u, BitConverter.ToUInt32(b, 4));
            Eq(AsusPerformance.ThermalPolicy, BitConverter.ToUInt32(b, 8));
            // Same layout as the power limits' buffer.
            True(b.SequenceEqual(AsusAcpiLimit.Command(AsusPerformance.ThermalPolicy, 1)), "matches the power limit's");
        }),
        ("Performance: Linux's platform profile names, from what the machine offers", () =>
        {
            string[] asus = ["quiet", "balanced", "performance"];
            string[] lenovo = ["low-power", "balanced", "balanced-performance", "performance", "custom"];
            Eq("quiet", LinuxPerformance.KernelName(0, asus));
            Eq("low-power", LinuxPerformance.KernelName(0, lenovo));
            Eq("balanced", LinuxPerformance.KernelName(1, lenovo));
            Eq("performance", LinuxPerformance.KernelName(2, lenovo));
            Eq(null, LinuxPerformance.KernelName(0, ["balanced", "performance"]));
        }),
        ("Profiles: mode and fan are saved per game; a maker's mode and the power limit replace each other", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-profiles-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var p = new PowerProfiles(file);
                p.Save(null, null, mode: 1);
                p.Save("g", "Game", power: 20);
                p.Save("g", "Game", fanMax: true);
                Eq(1, p.Effective("g").Mode);       // the default's mode fills in
                Eq(true, p.Effective("g").FanMax);
                Eq(false, p.Effective(null).FanMax ?? false);
                p.Save("g", "Game", mode: 2, forgetPower: true); // Lenovo: its own mode sets its own limits
                Eq(null, p.For("g")!.Power);
                Eq(2, p.For("g")!.Mode);
                p.Save("g", "Game", power: 12, forgetMode: true); // moving the slider leaves the mode
                Eq(null, p.For("g")!.Mode);
                Eq(12, new PowerProfiles(file).For("g")!.Power); // kept on disk
                Eq(true, new PowerProfiles(file).For("g")!.FanMax);
            }
            finally { File.Delete(file); }
        }),
        ("Handheld buttons: Library opens the menu; let go late was a hold; only the switcher counts as the system's answer", () =>
        {
            True(HandheldButtons.IsMenuPress([0x5A, 0x93]), "Library (ROG Xbox Ally)");
            var t = new PressTiming();
            t.Feed(0x38, 1000);
            Eq(ButtonPress.Long, t.Feed(0, 1900));
            t = new PressTiming();
            t.Feed(0x38, 1000);
            Eq(ButtonPress.None, t.Feed(0, 1100));
            Eq(ButtonPress.Short, t.Tick(1300));
            True(AppSwitcher.IsSwitcher("explorer", "XamlExplorerHostIslandWindow"), "Task View");
            True(!AppSwitcher.IsSwitcher("explorer", "Progman"), "the desktop");
            True(!AppSwitcher.IsSwitcher("ArmouryCrate", "X"), "Armoury Crate");
        }),
        ("Wi-Fi: nmcli's list, one row each, the password checked, and the profile Windows is given", () =>
        {
            var list = XStream.Core.Network.Wifi.Tidy(XStream.Core.Network.Wifi.ParseNm("*:Home\\:5G:80:WPA2\n :Cafe:40:\n :Home\\:5G:30:WPA2\n :Work:60:WPA2 802.1X\n ::50:WPA2", new HashSet<string> { "Cafe" }));
            Eq("Home:5G,Work,Cafe", string.Join(',', list.Select(n => n.Name)));
            True(list[0].Connected && list[0].Signal == 80 && list[0].Secured, "connected, strongest");
            True(list[2].Saved && !list[2].Secured, "saved and open");
            True(XStream.Core.Network.Wifi.Check(list[1], "password1") is not null, "account networks aren't joined here");
            True(XStream.Core.Network.Wifi.Check(list[0], "short") is not null && XStream.Core.Network.Wifi.Check(list[0], "longenough") is null, "length");
            var xml = System.Xml.Linq.XDocument.Parse(XStream.Core.Network.Wifi.WindowsProfile("A & B", "sae", "p<&>\"word"));
            True(xml.Descendants().Any(e => e.Name.LocalName == "keyMaterial" && e.Value == "p<&>\"word") && xml.Descendants().Any(e => e.Value == "WPA3SAE") && xml.Descendants().Any(e => e.Value == "412026 2042".Replace(" ", "")), "escaped");
            Eq(4, XStream.Core.Network.WifiStatus.Bars4(80)); Eq(1, XStream.Core.Network.WifiStatus.Bars4(5));
        }),
        ("Xbox at home: its address is tried at the streaming port too, and what's in the way is said", () =>
        {
            var c = new XStream.Core.Xbox.IceCandidate("candidate:1 1 UDP 100 192.168.1.5 50000 typ host", "0", 0);
            Eq(2, XStream.WebRtc.LanPath.Expand([c]).Count());
            Eq(1, XStream.WebRtc.LanPath.Expand([c with { Candidate = c.Candidate.Replace("50000", "9002") }]).Count());
            Eq(1, XStream.WebRtc.LanPath.Expand([c with { Candidate = c.Candidate.Replace("192.168.1.5", "8.8.8.8") }]).Count());
            True(XStream.WebRtc.LanPath.Words(true, true, false, true).Contains("Firewall"), "firewall");
            True(XStream.WebRtc.LanPath.Words(true, false, false, true).Contains("isolation"), "isolation");
        }),
        ("Handheld button: only Armoury Crate's windows are sent away", () =>
        {
            True(HandheldButtons.IsMakerApp("ArmouryCrateSE"), "Armoury Crate SE");
            True(HandheldButtons.IsMakerApp("ArmouryCrate"), "Armoury Crate");
            True(HandheldButtons.IsMakerApp("CommandCenter"), "Command Center");
            True(!HandheldButtons.IsMakerApp("Vexel"), "not Vexel");
            True(!HandheldButtons.IsMakerApp("steam"), "not Steam");
        }),
        ("Startup sound: 2.4 s of stereo, quiet at both ends, never clipping", () =>
        {
            var pcm = XStream.Core.Audio.BootSound.Render();
            Eq((int)(XStream.Core.Audio.BootSound.Seconds * XStream.Core.Audio.BootSound.Rate) * 2, pcm.Length);
            float peak = pcm.Max(Math.Abs);
            True(peak is > 0.4f and < 0.5f, $"peak {peak}");
            True(Math.Abs(pcm[^1]) < 0.01 && Math.Abs(pcm[^2]) < 0.01, "fades out");
            True(pcm.Take(480).All(x => Math.Abs(x) < 0.05), "starts softly");
            True(pcm.SequenceEqual(XStream.Core.Audio.BootSound.Render()), "the same every time");
            var wav = XStream.Core.Audio.BootSound.Wav();
            Eq("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
            Eq(44 + pcm.Length * 2, wav.Length);
        }),
        ("Navigation sounds: short, quiet, no clicks at either end, and mixed without going over full scale", () =>
        {
            foreach (var s in Enum.GetValues<XStream.Core.Audio.UiSound>())
            {
                var pcm = XStream.Core.Audio.UiSounds.Render(s);
                True(pcm.Length <= XStream.Core.Audio.UiSounds.Rate * 2 * 0.4, $"{s} is short");
                float peak = pcm.Max(Math.Abs);
                True(peak is > 0.05f and < 0.5f, $"{s} peak {peak}");
                True(Math.Abs(pcm[0]) < 0.01 && Math.Abs(pcm[^1]) < 0.01, $"{s} starts and ends at silence");
            }
            var mix = XStream.Core.Audio.UiSounds.Mix([0.9f, 0.2f], [0.5f, 0.5f, 0.5f, 0.5f], 0.5);
            Eq(4, mix.Length);
            Eq(1f, mix[0]);
            True(Math.Abs(mix[1] - 0.45f) < 1e-6 && Math.Abs(mix[3] - 0.25f) < 1e-6, "laid over what's playing");
        }),
        ("Volume: wpctl's and pactl's answers", () =>
        {
            Eq(45, Volume.ParseWpctl("Volume: 0.45"));
            Eq(100, Volume.ParseWpctl("Volume: 1.00 [MUTED]"));
            Eq(null, Volume.ParseWpctl("nothing"));
            Eq(45, Volume.ParsePactl("Volume: front-left: 29491 /  45% / -20.81 dB,   front-right: 29491 /  45% / -20.81 dB"));
        }),
        ("Display: xrandr's and kscreen-doctor's modes, and which sizes and rates are offered", () =>
        {
            var x = LinuxDisplay.ParseXrandr("""
                Screen 0: minimum 320 x 200, current 1920 x 1080, maximum 16384 x 16384
                eDP-1 connected primary 1920x1080+0+0 (normal left inverted right x axis y axis) 309mm x 174mm
                   1920x1080    120.00*+  60.00
                   1280x720      60.00
                HDMI-1 disconnected (normal left inverted right x axis y axis)
                """, out var output);
            Eq("eDP-1", output);
            Eq(3, x.Count);
            Eq(new DisplayMode(1920, 1080, 120), x.Single(m => m.Current).Mode);
            var k = LinuxDisplay.ParseKscreen("Output: 1 eDP-1 enabled connected priority 1 Panel Modes: 1:1920x1200@60*! 2:1920x1200@120 3:1280x800@60 Geometry: 0,0 1920x1200", out var kout);
            Eq("eDP-1", kout);
            Eq(new DisplayMode(1920, 1200, 60), k.Single(m => m.Current).Mode);
            DisplayMode[] modes = [new(1920, 1080, 120), new(1920, 1080, 60), new(1600, 900, 60), new(1280, 720, 60), new(1024, 768, 60), new(1280, 800, 60)];
            var sizes = XStream.Core.Handheld.Display.Sizes(modes);
            True(sizes.SequenceEqual(new[] { (1920, 1080), (1600, 900), (1280, 720) }), "same shape as the screen, biggest first");
            True(XStream.Core.Handheld.Display.Sizes(modes, new DisplayMode(1280, 800, 60)).Contains((1280, 800)), "the one in use is offered");
            True(XStream.Core.Handheld.Display.Rates(modes, 1920, 1080).SequenceEqual(new[] { 120, 60 }), "highest first");
            Eq((1920, 1080), DisplayMode.ParseKey("1920x1080"));
        }),
        ("CPU boost: powercfg's AC and battery values", () =>
        {
            var text = """
                Power Setting GUID: be337238-0d82-4146-a960-4f3749d470c7  (Processor performance boost mode)
                  Possible Setting Index: 000
                  Possible Setting Friendly Name: Disabled
                Current AC Power Setting Index: 0x00000002
                Current DC Power Setting Index: 0x00000000
                """;
            Eq((2, 0), XStream.Core.Handheld.CpuBoost.ParsePowercfg(text));
            Eq(null, XStream.Core.Handheld.CpuBoost.ParsePowercfg("nothing"));
        }),
        ("Lights: colours, and the ROG Ally's packets (colour, set, apply; off is brightness 0)", () =>
        {
            Eq(((byte)61, (byte)220, (byte)151), Lighting.Parse("#3DDC97"));
            Eq(null, Lighting.Parse("off"));
            var on = Lighting.AllyPackets("#FF0000");
            True(on.All(p => p.Length == 64), "64-byte reports");
            foreach (byte id in new byte[] { 0x5A, 0x5D })
            {
                var mine = on.Where(p => p[0] == id && p[1] != 0xD1).ToList();
                True(mine.Select(p => p[1]).SequenceEqual(new byte[] { (byte)'A', 0xBA, 0xB3, 0xB5, 0xB4 }), "hello, brightness, colour, set, apply");
                True(mine[2][4] == 0xFF && mine[2][5] == 0 && mine[2][6] == 0, "red");
            }
            var off = Lighting.AllyPackets("off");
            True(off.Count(p => p[1] == 0xBA) == 2 && off.Where(p => p[1] == 0xBA).All(p => p[4] == 0) && off.All(p => p[1] != 0xB3), "brightness 0");
            True(Lighting.Swatches.Any(sw => sw.Color == "off"), "an off swatch");
        }),
        ("Profiles: volume, screen, CPU boost and lights are kept per game too", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-profiles-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var p = new PowerProfiles(file);
                p.Change(null, null, x => x with { Volume = 40 });
                p.Change("g", "Game", x => x with { Resolution = "1280x720", RefreshRate = 60, CpuBoost = false, Lights = "off" });
                var e = new PowerProfiles(file).Effective("g");
                Eq(40, e.Volume);
                Eq("1280x720", e.Resolution);
                Eq(60, e.RefreshRate);
                Eq(false, e.CpuBoost);
                Eq("off", e.Lights);
                Eq("Game", new PowerProfiles(file).For("g")!.Title);
                True(!new PowerProfile { Lights = "off" }.IsEmpty, "lights alone make a profile");
            }
            finally { File.Delete(file); }
        }),
        ("Controller mode: the ROG Ally's mode and commit reports, and what Auto means", () =>
        {
            var desk = XStream.Core.Handheld.ControllerMode.AllyPackets("desktop");
            Eq(2, desk.Count);
            True(desk[0][0] == 0x5A && desk[0][1] == 0xD1 && desk[0][2] == 0x01 && desk[0][4] == 0x03, "mouse mode");
            True(desk[1][1] == 0xD1 && desk[1][2] == 0x0A, "commit");
            Eq((byte)0x01, XStream.Core.Handheld.ControllerMode.AllyPackets("gamepad")[0][4]);
            Eq("gamepad", XStream.Core.Handheld.ControllerMode.Resolve("auto", playing: true, vexelInFront: false));
            Eq("gamepad", XStream.Core.Handheld.ControllerMode.Resolve("auto", playing: false, vexelInFront: true));
            Eq("desktop", XStream.Core.Handheld.ControllerMode.Resolve("auto", playing: false, vexelInFront: false));
            Eq("desktop", XStream.Core.Handheld.ControllerMode.Resolve("desktop", playing: true, vexelInFront: true));
        }),
        ("AMD: Fluid Motion Frames, RSR and the frame rate limit are kept per game; nothing loads off Windows", () =>
        {
            var file = Path.Combine(Path.GetTempPath(), "vexel-profiles-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var p = new PowerProfiles(file);
                p.Change("g", "Game", x => x with { FrameGeneration = true, SuperResolution = false, FrameLimit = 40 });
                var g = new PowerProfiles(file).For("g")!;
                Eq(true, g.FrameGeneration);
                Eq(false, g.SuperResolution);
                Eq(40, g.FrameLimit);
                True(!new PowerProfile { FrameLimit = 0 }.IsEmpty, "\"no limit\" is a setting too");
            }
            finally { File.Delete(file); }
            if (!OperatingSystem.IsWindows()) Eq(null, AmdGraphics.Open());
        }),
    ];
}
