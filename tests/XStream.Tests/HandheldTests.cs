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
        ("Power limit text: watts, or Windows' power mode names", () =>
        {
            var mode = new WindowsPowerMode(null);
            Eq("Battery saver", mode.Describe(0));
            Eq("Best performance", mode.Describe(2));
            Eq("15 W", new NoLimit("x").Describe(15));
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
        ("ROG Ally buttons: report 0x5A with Armoury Crate or Command Center opens the menu; other keys don't", () =>
        {
            True(HandheldButtons.IsMenuPress([0x5A, 0x38, 0, 0]), "Armoury Crate");
            True(HandheldButtons.IsMenuPress([0x5A, 0xA6]), "Command Center");
            True(!HandheldButtons.IsMenuPress([0x5A, 0xA7]), "M1");
            True(!HandheldButtons.IsMenuPress([0x5A, 0x00]), "release");
            True(!HandheldButtons.IsMenuPress([0x01, 0x38]), "another report");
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
        }),
    ];
}
