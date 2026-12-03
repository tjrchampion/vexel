using System.Buffers.Binary;
using System.Text;
using XStream.Core.Local;
using XStream.Core.Market;

/// <summary>Favourites, collections, artwork, owned games, achievements from other places, and the wishlist.</summary>
static class ShelfTests
{
    private static void Eq<T>(T expected, T actual) { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}"); }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }
    private static void In(Action<string> run)
    {
        var d = Path.Combine(Path.GetTempPath(), "vexel-shelf-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        try { run(d); } finally { Directory.Delete(d, true); }
    }
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] U(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }
    private static byte[] Z(string s) => Encoding.UTF8.GetBytes(s + "\0");

    public static readonly (string, Action)[] All =
    [
        ("Shelf: favourites and collections are kept, renamed and deleted; names are tidied and never double up", () => In(d =>
        {
            string f = Path.Combine(d, "shelf.json");
            var s = new GameShelf(f);
            True(s.ToggleFavourite("halo"), "on");
            var c = s.Create("  Couch   co-op ")!;
            Eq("Couch co-op", c.Name);
            True(ReferenceEquals(c, s.Create("couch CO-OP")) && s.Create("   ") is null, "one of each name");
            True(s.Toggle(c, "halo") && !s.Toggle(c, "halo") && s.Toggle(c, "tetris"), "in and out");
            s.Create("Other");
            True(!s.Rename(c, "other") && s.Rename(c, "Sofa") && s.Rename(c, "SOFA"), "rename");
            var again = new GameShelf(f);
            True(again.IsFavourite("halo") && again.Collections.Count == 2 && again.Collection("sofa")!.Games.Single() == "tetris", "kept");
            again.Delete(again.Collection("Sofa")!);
            Eq(1, new GameShelf(f).Collections.Count);
            File.WriteAllText(f, "{ broken");
            Eq(0, new GameShelf(f).Collections.Count);
            True(File.Exists(f + ".bad"), "a file that can't be read is kept aside, not lost");
        })),
        ("Shelf: chosen pictures are copied, replaced and cleared; only pictures are taken", () => In(d =>
        {
            var s = new GameShelf(Path.Combine(d, "shelf.json"));
            byte[] jpg = [0xFF, 0xD8, 0xFF, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1], png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0, 0, 0, 0, 0, 0, 0, 0];
            True(s.SetArt("a", "<html></html> not a picture"u8.ToArray()) is not null && s.Art("a") is null, "not a picture");
            True(s.SetArt("a", jpg) is null && s.Art("a")!.EndsWith(".jpg"), "jpg");
            string first = s.Art("a")!;
            True(s.SetArt("a", png) is null && s.Art("a")!.EndsWith(".png") && !File.Exists(first), "replaced, the old one gone");
            s.ClearArt("a");
            True(s.Art("a") is null && Directory.GetFiles(Path.Combine(d, "chosen-art")).Length == 0, "cleared");
        })),
        ("Shelf: what was there the first time isn't new; what comes after is", () => In(d =>
        {
            var s = new GameShelf(Path.Combine(d, "shelf.json"));
            var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
            s.Saw(["a", "b"], now);
            s.Saw(["a", "b", "c"], now.AddDays(1));
            True(s.FirstSeen("a") is null && s.FirstSeen("c") == now.AddDays(1) && s.FirstSeen("z") is null, "seen");
        })),
        ("Library: sorted by name, last played, most played and newest; ties and unknowns A to Z", () =>
        {
            string[] games = ["Delta", "Alpha", "Charlie", "Bravo"];
            string Order(string how) => string.Join("", GameShelf.Sorted(games, how, g => g,
                g => g == "Charlie" ? DateTimeOffset.UtcNow : g == "Delta" ? DateTimeOffset.UtcNow.AddDays(-1) : null,
                g => TimeSpan.FromHours(g == "Bravo" ? 5 : 0), g => g == "Delta" ? DateTimeOffset.UtcNow : null).Select(g => g[0]));
            Eq("ABCD", Order("name")); Eq("CDAB", Order("recent")); Eq("BACD", Order("played")); Eq("DABC", Order("new")); Eq("ABCD", Order("nonsense"));
        }),
        ("Owned games: Steam's appinfo (with and without a string table) and packageinfo", () =>
        {
            byte[] App(uint id, string[]? keys, params (string K, string V)[] common)
            {
                byte[] K(string k) => keys is null ? Z(k) : U((uint)Array.IndexOf(keys, k));
                var vdf = Cat([0], K("appinfo"), [0], K("common"), Cat(common.Select(c => Cat([1], K(c.K), Z(c.V))).ToArray()), [2], K("gameid"), U(7), [8], [8], [8]);
                var body = Cat(new byte[60], vdf);
                return Cat(U(id), U((uint)body.Length), body);
            }
            string[] keys = ["appinfo", "common", "name", "type", "oslist", "gameid"];
            (string, string)[] c = [("name", "Portal 2"), ("type", "Game"), ("oslist", "windows,macos")];
            var old = Cat(U(0x07564428), U(1), App(620, null, c), App(10, null, ("name", "Tool"), ("type", "Tool")), U(0));
            var bodies = Cat(App(620, keys, c), U(0));
            var table = Cat(U((uint)keys.Length), Cat(keys.Select(Z).ToArray()));
            var off = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(off, 16 + bodies.Length);
            var recent = Cat(U(0x07564429), U(1), off, bodies, table);
            foreach (var data in new[] { old, recent })
            {
                var apps = SteamAppInfo.Apps(data, new HashSet<uint> { 620 });
                Eq(new SteamApp("620", "Portal 2", "game", "windows,macos"), apps["620"]);
                Eq(1, apps.Count);
            }
            byte[] Pack(uint id, params uint[] apps) => Cat(U(id), new byte[32], [0], Z(id.ToString()), [2], Z("packageid"), U(id), [0], Z("appids"),
                Cat(apps.Select((a, i) => Cat([2], Z(i.ToString()), U(a))).ToArray()), [8], [8], [8]);
            var packs = Cat(U(0x06565528), U(1), Pack(0, 7, 8), Pack(55, 620, 400), U(0xFFFFFFFF));
            True(SteamAppInfo.Packages(packs).SetEquals([620u, 400u]), "Steam's own package (0) is left out");
            True(SteamAppInfo.Apps([1, 2, 3], new HashSet<uint>()).Count == 0 && SteamAppInfo.Packages(packs.AsSpan(0, 60)).Count == 0 && SteamAppInfo.Apps(old.AsSpan(0, 90), new HashSet<uint> { 620 }).Count == 0, "cut short: nothing, no crash");
        }),
        ("Owned games: Epic's catalogue gives games, not add-ons or Unreal assets, and opens the install step", () =>
        {
            var g = OwnedGames.ParseEpic("""
                [{"id":"i1","namespace":"fn","title":"Fortnite","categories":[{"path":"games"}],"releaseInfo":[{"appId":"Fort"}],"keyImages":[{"type":"DieselGameBoxTall","url":"https://x/y.jpg"},{"type":"DieselGameBox","url":"http://insecure/z.jpg"}]},
                 {"id":"i2","namespace":"fn","title":"Skin","categories":[{"path":"addons"},{"path":"games"}],"releaseInfo":[{"appId":"S"}]},
                 {"id":"i3","namespace":"fn","title":"DLC","mainGameItem":{"id":"i1"},"categories":[{"path":"games"}],"releaseInfo":[{"appId":"D"}]},
                 {"id":"i4","namespace":"ue","title":"Asset","categories":[{"path":"games"}],"releaseInfo":[{"appId":"U"}]}]
                """).Single();
            Eq("epic:Fort", g.Id);
            Eq("com.epicgames.launcher://apps/fn%3Ai1%3AFort?action=install", g.Install.Url);
            Eq("https://x/y.jpg", string.Join(",", g.ArtUrls!));
        }),
        ("Owned games: Heroic's lists, installed or not, without DLC; Galaxy's titles and achievement counts", () => In(d =>
        {
            Directory.CreateDirectory(Path.Combine(d, "store_cache"));
            File.WriteAllText(Path.Combine(d, "store_cache", "gog_library.json"), """{"games":[{"app_name":"1","title":"A","is_installed":false,"art_cover":"https://a/a.jpg"},{"app_name":"2","title":"B","install":{"is_dlc":true}}]}""");
            var g = OwnedGames.Heroic(d).Single();
            True(g.Id == "heroic:gog:1" && g.Install.Url == "heroic://launch?appName=1&runner=gog" && g.ArtUrls![0] == "https://a/a.jpg", g.Id);
            Eq("Cyberpunk 2077", GalaxyDb.Title("""{"title":"Cyberpunk 2077"}"""));
            True(GalaxyDb.Count("""{"all":57,"unlocked":9}""") is { Total: 57, Unlocked: 9 } && GalaxyDb.Count("null") is null && GalaxyDb.Count("""{"all":0,"unlocked":0}""") is null && GalaxyDb.Count("oops") is null, "counts");
        })),
        ("RetroAchievements: your games by name and system, and the newest you've earned", () =>
        {
            var games = RetroAchievements.ParseGames("""{"Results":[{"GameID":1,"Title":"Tetris","ConsoleName":"Game Boy","MaxPossible":20,"NumAwarded":5},{"GameID":2,"Title":"Tetris","ConsoleName":"NES/Famicom","MaxPossible":10,"NumAwarded":"9"},{"GameID":3,"Title":"Empty","ConsoleName":"NES","MaxPossible":0,"NumAwarded":0}]}""");
            Eq(1, RetroAchievements.Match(games, "Tetris", "Game Boy")!.Id);
            Eq(2, RetroAchievements.Match(games, "tetris", null)!.Id);
            True(RetroAchievements.Match(games, "Empty", null) is null && RetroAchievements.Match(games, "Zelda", null) is null, "none");
            var r = RetroAchievements.ParseRecent("""{"Achievements":{"1":{"Title":"Old","Description":"a","DateEarned":"2026-01-01 10:00:00"},"2":{"Title":"New","Description":"b","DateEarned":"2026-05-01 10:00:00"},"3":{"Title":"Not yet","Description":"c"}}}""");
            Eq("New,Old", string.Join(",", r.Select(x => x.Name)));
        }),
        ("Wishlist: says when a price drops, once per sale, at the level you chose; a new sale is news again", () => In(d =>
        {
            string f = Path.Combine(d, "w.json");
            var w = new Wishlist(f);
            var t = DateTimeOffset.UtcNow;
            ItadDeal D(decimal price, int cut, string cur = "GBP") => new(new(1, "Shop"), new(price, cur), new(40, cur), cut, null, null, null, null, "https://x");
            int Tell(decimal price, int cut, decimal? low = null, string cur = "GBP") => w.Checked([("a", D(price, cut, cur), low is { } l ? new(l, cur) : null)], t).Count;
            w.Add("a", "A", null, new(40, "GBP"), t);
            Eq(0, Tell(40, 0)); Eq(1, Tell(30, 25)); Eq(0, Tell(30, 25)); Eq(1, Tell(20, 50)); Eq(0, Tell(30, 25));
            Eq(0, Tell(40, 0)); Eq(1, Tell(30, 25));
            w.SetAlert("a", PriceAlert.ThreeQuarters);
            Eq(0, Tell(20, 50)); Eq(1, Tell(10, 75));
            w.SetAlert("a", PriceAlert.LowestEver);
            Eq(0, Tell(40, 0, 8)); Eq(0, Tell(9, 78, 8)); Eq(1, Tell(8, 80, 8));
            w.SetAlert("a", PriceAlert.Off); Eq(0, Tell(1, 98)); True(!w.Due(t.AddDays(9)), "nothing to look at");
            w.SetAlert("a", PriceAlert.AnyDrop);
            Eq(0, Tell(30, 25, null, "USD")); // another country's first price isn't a drop
            True(!w.Due(t.AddHours(5)) && w.Due(t.AddHours(6)), "every six hours");
            var again = new Wishlist(f);
            True(again.Find("a")!.Currency == "USD" && again.Find("a")!.Alert == PriceAlert.AnyDrop, "kept");
            again.Add("b", "B", null, null, t);
            Eq(0, again.Checked([("b", D(20, 50), null)], t).Count); // imported, on sale already: not a drop
        })),
        ("Wishlist: Steam's list in the order you want it, with names", () =>
        {
            Eq("3,1,2", string.Join(",", SteamWishlist.Apps("""{"response":{"items":[{"appid":1,"priority":2},{"appid":2,"priority":0},{"appid":3,"priority":1}]}}""")));
            Eq(0, SteamWishlist.Apps("""{"response":{}}""").Count());
            Eq((620, "Portal 2"), SteamWishlist.Names("""{"response":{"store_items":[{"appid":620,"name":"Portal 2"},{"appid":5}]}}""").Single());
        }),
        ("Store: buying opens the store's app with its tags kept, when it's installed; the browser otherwise", () =>
        {
            string? L(string u, bool has = true) => StoreApp.Link(new Uri(u), _ => has);
            Eq("steam://openurl/https://store.steampowered.com/app/620/Portal_2?utm=x", L("https://store.steampowered.com/app/620/Portal_2?utm=x"));
            Eq(null, L("https://store.steampowered.com/app/620/", false));
            Eq(null, L("https://store.steampowered.com/agecheck/"));
            Eq("com.epicgames.launcher://store/p/hades?epic_creator_id=1", L("https://store.epicgames.com/en-US/p/hades?epic_creator_id=1"));
            Eq("goggalaxy://openStoreUrl/www.gog.com/en/game/witcher?as=1", L("https://www.gog.com/en/game/witcher?as=1"));
            Eq("ms-windows-store://pdp/?ProductId=9NBLGGH4R315&cid=2", L("https://www.microsoft.com/en-gb/p/halo/9nblggh4r315?cid=2"));
            Eq("ms-windows-store://pdp/?ProductId=9NBLGGH4R315", L("https://www.xbox.com/en-GB/games/store/a-name-here/9NBLGGH4R315"));
            Eq(null, L("https://www.fanatical.com/en/game/x"));
        }),
        ("Emulators: names tidied from files", () =>
        {
            Eq("The Legend of Zelda: A Link to the Past", Emulation.Title("/r/Legend of Zelda, The - A Link to the Past (USA) (Rev 1) [!].sfc"));
            Eq("Super Mario World", Emulation.Title("Super Mario World (USA).zip"));
            Eq("Metal Slug X", Emulation.Title("Metal_Slug_X.chd"));
            Eq("(weird)", Emulation.Title("(weird).nes"));
            Eq("Super Nintendo", Emulation.SystemOf("/x/SNES/")!.Name);
            True(Emulation.SystemOf("/x/holiday photos") is null, "not a system");
            Eq("a (Track 1).bin,b.bin", string.Join(",", Emulation.Named("FILE \"a (Track 1).bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00\nFILE b.bin BINARY\n")));
            Eq("Game (Disc 1).chd,Game (Disc 2).chd", string.Join(",", Emulation.Named("#EXTM3U\r\nGame (Disc 1).chd\r\nGame (Disc 2).chd\r\n")));
            Eq("track01.bin,track 02.raw", string.Join(",", Emulation.Named("3\n1 0 4 2352 track01.bin 0\n2 600 0 2352 \"track 02.raw\" 0")));
        }),
        ("Emulators: folders by system, one entry a game, discs as one; played by its own emulator, else RetroArch's core", () => In(d =>
        {
            void F(string p, string text = "x") { p = Path.Combine(d, p); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
            F("roms/snes/Zelda (USA).sfc"); F("roms/snes/Zelda (Europe).sfc"); F("roms/snes/Zelda (USA) (Beta).sfc"); F("roms/snes/readme.txt"); F("roms/snes/sub/Metroid (Japan).smc");
            F("roms/psx/FF7/FF7 (Disc 1).chd"); F("roms/psx/FF7/FF7 (Disc 2).chd"); F("roms/psx/FF7/FF7.m3u", "FF7 (Disc 1).chd\nFF7 (Disc 2).chd\n");
            F("roms/psx/Crash.cue", "FILE \"Crash.bin\" BINARY\n"); F("roms/psx/Crash.bin"); F("roms/ps2/Ico.iso"); F("roms/photos/cat.iso");
            string ra = OperatingSystem.IsWindows() ? "RetroArch/retroarch.exe" : OperatingSystem.IsMacOS() ? "RetroArch.app/Contents/MacOS/RetroArch" : "retroarch";
            F("apps/" + ra);
            string end = OperatingSystem.IsWindows() ? "dll" : OperatingSystem.IsMacOS() ? "dylib" : "so";
            F("cores/bsnes_libretro." + end); F("cores/snes9x_libretro." + end);
            var em = new Emulators([Path.Combine(d, "apps")], [Path.Combine(d, "cores")], _ => false);
            var found = Emulation.Scan([Path.Combine(d, "roms")], em);
            Eq("Crash,FF7,Ico,Metroid,Zelda", string.Join(",", found.Select(r => r.Title).Order()));
            var zelda = found.First(r => r.Title == "Zelda");
            True(zelda.Path.EndsWith("Zelda (USA).sfc") && zelda.Program == "RetroArch" && zelda.Launch!.Args![^2].Contains("snes9x_libretro") && zelda.Launch.Args[^1] == zelda.Path, "the USA copy, the best core there");
            True(found.First(r => r.Title == "FF7").Path.EndsWith("FF7.m3u"), "the list of discs");
            True(found.First(r => r.Title == "Ico").Launch is null && Emulators.Suggest(found.First(r => r.Title == "Ico").System).StartsWith("PCSX2"), "nothing plays it: say what would");
            Eq("https://raw.githubusercontent.com/libretro-thumbnails/Nintendo_-_Super_Nintendo_Entertainment_System/master/Named_Boxarts/Zelda%20%28USA%29.png", Emulation.ArtUrls(zelda)[0]);
            Eq(2, Emulation.Scan([Path.Combine(d, "roms", "snes")], em).Count); // a system's folder on its own
        })),
        ("Game stats: the processor's line, Linux's sensors, and what's shown", () => In(d =>
        {
            Eq((ulong)500, XStream.Core.Handheld.PerfStats.ParseStat("cpu  100 0 100 400 100 0 0 0 0 0\ncpu0 1 1 1 1")!.Value.Idle);
            Eq((ulong)700, XStream.Core.Handheld.PerfStats.ParseStat("cpu  100 0 100 400 100 0 0 0 0 0")!.Value.All);
            void F(string p, string t) { p = Path.Combine(d, p); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, t + "\n"); }
            F("class/hwmon/hwmon1/name", "amdgpu"); F("class/hwmon/hwmon1/temp1_input", "63000"); F("class/hwmon/hwmon1/power1_average", "14200000");
            F("class/hwmon/hwmon2/name", "k10temp"); F("class/hwmon/hwmon2/temp1_input", "71500");
            F("class/drm/card0/device/gpu_busy_percent", "88");
            F("class/power_supply/BAT1/status", "Discharging"); F("class/power_supply/BAT1/current_now", "2000000"); F("class/power_supply/BAT1/voltage_now", "8000000");
            if (!OperatingSystem.IsWindows())
            {
                var s = XStream.Core.Handheld.PerfStats.LinuxRead(new(Fps: 58, Cpu: 40, Battery: 72), d, File.Exists);
                Eq("FPS 58|GPU 88% 63°|GPU power 14 W|CPU 40% 72°|Battery 16 W · 72%", string.Join("|", XStream.Core.Handheld.PerfStats.Lines(s, true).Select(l => l.Name + " " + l.Value)));
                Eq("FPS 58|Battery 16 W", string.Join("|", XStream.Core.Handheld.PerfStats.Lines(s, false).Select(l => l.Name + " " + l.Value)));
            }
            Eq(0, XStream.Core.Handheld.PerfStats.Lines(new(), true).Count);
        })),
        ("Local layouts: the virtual controller's reports, Linux's codes, HidHide's list, and a ROG Ally's own", () =>
        {
            Eq(0x2AA004u, XStream.Core.Input.ViGEmPad.Code(0, 2)); Eq(0x2AA808u, XStream.Core.Input.ViGEmPad.Code(0x201, 2)); Eq(0x2AE804u, XStream.Core.Input.ViGEmPad.Code(0x200, 3));
            var all = XStream.Core.Xbox.GamepadButtons.A | XStream.Core.Xbox.GamepadButtons.Menu | XStream.Core.Xbox.GamepadButtons.Nexus | XStream.Core.Xbox.GamepadButtons.DPadLeft;
            Eq(all, XStream.Core.Input.XInputBackend.Map(0, XStream.Core.Input.ViGEmPad.Buttons(all), 0, 0, 0, 0, 0, 0).Buttons);
            var s = new XStream.Core.Xbox.GamepadState(0, all, 1, 1, -1, 0, 1, 0);
            Eq("0:32767,1:-32767,2:255,3:-32767,4:0,5:0,16:-1,17:0", string.Join(",", XStream.Core.Input.UinputPad.Axes(s).Select(a => $"{a.Code}:{a.Value}")));
            Eq(XStream.Core.Xbox.GamepadButtons.X, XStream.Core.Input.GrabbedPads.Key(0x133, false)); Eq(XStream.Core.Xbox.GamepadButtons.Y, XStream.Core.Input.GrabbedPads.Key(0x133, true));
            var a1 = XStream.Core.Input.GrabbedPads.Abs(default, 1, 255, 0, 255); Eq(-1f, a1.LeftY);
            Eq(XStream.Core.Xbox.GamepadButtons.DPadUp, XStream.Core.Input.GrabbedPads.Abs(default, 0x11, -1, -1, 1).Buttons);
            Eq("HID\\A,USB\\B", string.Join(",", XStream.Core.Input.HidHide.Devices("""x [{"friendlyName":"Pad","devices":[{"present":true,"deviceInstancePath":"HID\\A","baseContainerDeviceInstancePath":"USB\\B"},{"present":false,"deviceInstancePath":"HID\\GONE"}]}]""")));
            Eq(0, XStream.Core.Input.HidHide.Devices("nothing").Count);
            var usual = XStream.Core.Input.AllyRemap.Packets("");
            var m = XStream.Core.Input.AllyRemap.Packets("A=B,Paddle1=LB,DPadUp=None");
            byte[] Pair(IReadOnlyList<byte[]> l, byte p) => l.First(r => r[2] == 2 && r[3] == p);
            True(Pair(usual, 5)[6] == 1 && Pair(m, 5)[5] == 1 && Pair(m, 5)[6] == 2 && Pair(m, 5)[28] == 2, "A is B; B stays B");
            True(Pair(m, 8)[5] == 1 && Pair(m, 8)[6] == 5 && Pair(m, 8)[29] == 0x8F, "M1 is LB; M2 as usual");
            True(Pair(m, 1)[5] == 0 && Pair(m, 1)[6] == 0 && Pair(m, 1)[28] == 0x0A, "Up is nothing; Down as usual");
            Eq((byte)0xC, Pair(usual, 2)[28]);
        }),
        ("What to play: each mood picks what it says, with why; asking again gives others first", () =>
        {
            var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            PlayCandidate C(string t, double? days, double hours = 0, bool fav = false, double? len = null) => new(t, t, days is { } d ? now.AddDays(-d) : null, TimeSpan.FromHours(hours), fav, true, len);
            var games = new[] { C("Fresh", null), C("Now", 3, 2), C("Old", 300, 40), C("Nearly", 10, 8, len: 10), C("Tiny", null, len: 3), C("Dabbled", 300, 0.5) };
            string P(PlayMood m, int n = 3) => string.Join(",", WhatToPlay.Pick(games, m, now, new Random(1), count: n).Select(p => p.Game.Title).Order());
            Eq("Nearly,Now", P(PlayMood.CarryOn)); Eq("Fresh,Tiny", P(PlayMood.New)); Eq("Old", P(PlayMood.OldFavourite)); Eq("Nearly,Tiny", P(PlayMood.Short)); Eq(6, WhatToPlay.Pick(games, PlayMood.Anything, now, new Random(1), count: 9).Count);
            string Why(string t) => WhatToPlay.Pick(games, PlayMood.Anything, now, new Random(1), count: 9).First(p => p.Game.Title == t).Reason;
            Eq("About 2 h left", Why("Nearly")); Eq("Not started · takes about 3 h", Why("Tiny")); Eq("You haven't started it", Why("Fresh")); Eq("Last played 3 days ago", Why("Now"));
            True(Why("Old").StartsWith("40 h played, last in August 2025"), Why("Old"));
            var first = WhatToPlay.Pick(games, PlayMood.Anything, now, new Random(1)).Select(p => p.Game.Key).ToHashSet();
            True(WhatToPlay.Pick(games, PlayMood.Anything, now, new Random(1), first).All(p => !first.Contains(p.Game.Key)), "others");
            Eq("7", Igdb.Match("""[{"id":9,"name":"Portal"},{"id":7,"name":"Portal 2"}]""", XStream.Core.Xbox.GameLibrary.NameKey("PORTAL 2")));
            Eq(8.5, Igdb.Time("""[{"id":1,"hastily":10000,"normally":30600}]""")!.Value); True(Igdb.Time("[]") is null, "not known");
        }),
        ("Downloads: Steam's log and manifests, live, queued, paused, over; only scheduled updates aren't listed", () => In(d =>
        {
            Directory.CreateDirectory(Path.Combine(d, "steamapps")); Directory.CreateDirectory(Path.Combine(d, "logs"));
            void App(string id, string name, int flags, long total = 0, long done = 0, long stage = 0, long staged = 0) => File.WriteAllText(Path.Combine(d, "steamapps", $"appmanifest_{id}.acf"),
                $"\"AppState\"\n{{\n\"appid\" \"{id}\"\n\"name\" \"{name}\"\n\"StateFlags\" \"{flags}\"\n\"BytesToDownload\" \"{total}\"\n\"BytesDownloaded\" \"{done}\"\n\"BytesToStage\" \"{stage}\"\n\"BytesStaged\" \"{staged}\"\n}}\n");
            App("10", "Live", 1026, 1_000_000_000, 0); App("20", "Waiting", 2); App("30", "Scheduled", 6, 500); App("40", "Whole", 4, 500, 500);
            App("50", "Unpacking", 1030, 800, 800, 400, 100); App("60", "Held", 1538, 100, 30); App("70", "Stopped", 1026, 100, 90); App("80", "Finished", 1030, 10, 10);
            File.WriteAllText(Path.Combine(d, "logs", "content_log.txt"), string.Join("\r\n",
                "[2026-12-03 10:00:00] AppID 10 state changed : Update Required,Update Queued,Update Running,Update Started,",
                "[2026-12-03 10:00:01] AppID 10 update started : download 0/1000000000, store 0/0, reuse 0/0, delta 0/0, stage 0/2000 ",
                "[2026-12-03 10:00:01] AppID 10 App update changed : Running Update,Downloading,Staging,",
                "[2026-12-03 10:00:02] AppID 30 state changed : Update Required,Fully Installed, (Update delayed for 483143 secs)",
                "[2026-12-03 10:00:02] AppID 50 state changed : Update Required,Fully Installed,Update Queued,Update Running,Update Started,",
                "[2026-12-03 10:00:02] AppID 50 App update changed : Running Update,Staging,",
                "[2026-12-03 10:00:03] AppID 70 state changed : Update Required,Update Started,",
                "[2026-12-03 10:00:03] AppID 80 state changed : Fully Installed,",
                "[2026-12-03 10:00:05] Current download rate: 80.000 Mbps", ""));
            var at = new DateTime(2026, 12, 3, 10, 0, 30);
            string Say(bool on, DateTime when) => string.Join(",", Downloads.Steam(d, () => on, when).OrderBy(x => x.Id).Select(x => $"{x.Title}:{Downloads.Short(x)}"));
            Eq("Live:Downloading about 29%,Waiting:Waiting to download,Unpacking:Updating 25%,Held:Paused at 30%,Stopped:Paused at 90%", Say(true, at));
            Eq("Paused", Downloads.Short(Downloads.Steam(d, () => false, at).First(x => x.Id == "steam:10"))[..6]); Eq("Paused", Downloads.Short(Downloads.Steam(d, () => false, at).First(x => x.Id == "steam:20")));
            Eq(10_000_000.0, Downloads.Steam(d, () => true, at).First(x => x.Id == "steam:10").Speed!.Value);
            Eq("Live:Downloading about 94%", Say(true, at.AddMinutes(5)).Split(',')[0]); // 4 s and then 90 at the last speed: no further without news
            True(Downloads.Steam(d, () => true, at.AddMinutes(5)).First(x => x.Id == "steam:10").Speed is null, "an old speed isn't shown");
        })),
        ("Downloads: Battle.net's database, Epic's manifests, Heroic's queue and log, Windows' queue", () =>
        {
            byte[] V(ulong v) { var l = new List<byte>(); do { byte b = (byte)(v & 127); v >>= 7; l.Add((byte)(v > 0 ? b | 128 : b)); } while (v > 0); return [.. l]; }
            byte[] N(int no, ulong v) => [.. V((ulong)no << 3), .. V(v)];
            byte[] B(int no, byte[] x) => [.. V((ulong)no << 3 | 2), .. V((ulong)x.Length), .. x];
            byte[] S(int no, string x) => B(no, System.Text.Encoding.UTF8.GetBytes(x));
            byte[] D(int no, double x) => [.. V((ulong)no << 3 | 1), .. BitConverter.GetBytes(x)];
            byte[] P(string uid, string dir, bool whole, ulong total, ulong left, double part) => B(1, [.. S(1, uid), .. B(3, S(1, dir)), .. B(4, [.. B(1, [.. N(1, 1), .. N(3, whole ? 1u : 0)]), .. B(4, [.. D(2, part), .. N(4, total), .. N(5, left)])])]);
            byte[] db = [.. P("bna", "/a/Battle.net", false, 10, 5, 0.5), .. P("fenris", @"D:\Games\Diablo IV", false, 1000, 400, 0.6), .. P("s1", "/Applications/StarCraft", true, 10, 0, 1)];
            var bn = Downloads.BattleNet(db, () => true).Single();
            Eq("battlenet:fenris Diablo IV Updating 60%", $"{bn.Id} {bn.Title} {Downloads.Short(bn)}");
            Eq("0 of 1 MB", Downloads.Detail(bn with { Total = 1_000_000, Done = 400_000 })); Eq(0, Downloads.BattleNet(db[..30], () => true).Count(x => x.Id.Length == 0));
            string item = """{"AppName":"Sugar","DisplayName":"Rocket League","AppCategories":["public","games"],"bIsIncompleteInstall":true}""";
            Eq("Installing", Downloads.Short(Downloads.ParseEpic(item, false, () => true)!)); Eq("Paused", Downloads.Short(Downloads.ParseEpic(item, false, () => false)!));
            True(Downloads.ParseEpic(item.Replace("true", "false"), false, () => true) is null, "whole");
            string queue = """{"queue":[{"type":"install","params":{"appName":"a1","runner":"gog","sizeBytes":1000000000,"gameInfo":{"title":"Celeste: Farewell"}}},{"type":"update","params":{"appName":"b","runner":"legendary","gameInfo":{"title":"Next"}}}],"finished":[]}""";
            string log = "(14:03:05) [INFO]:    [Gog]:           Progress for Celeste: Farewell: 41.2%/512.3/00:01:12 Down: 10MB/s / Disk: 40MB/s\n(14:03:09) [INFO]:    [Gog]:           Progress for Celeste: Farewell: 50%/600/00:05:00 Down: 10MB/s / Disk: 40MB/s\n";
            var at = new DateTime(2026, 12, 3, 14, 3, 20);
            var h = Downloads.Heroic(queue, log, at);
            Eq("heroic:gog:a1 Downloading 50%,heroic:legendary:b Waiting to update", string.Join(",", h.Select(x => x.Id + " " + Downloads.Short(x))));
            Eq("0.5 of 1 GB · 10.5 MB/s · about 5 min left", Downloads.Detail(h[0]));
            Eq("Waiting to download", Downloads.Short(Downloads.Heroic(queue, log, at.AddMinutes(10))[0])); Eq(0, Downloads.Heroic("{\"que", null, at).Count);
            var have = new InstalledGame("xboxapp:Pub.Forza", "Forza Horizon", LocalStore.Xbox, new LocalLaunch());
            Eq("Forza Horizon Updating 30%", WindowsStoreQueue.Item("Pub.Forza_8wek", true, false, 3, 100, 30, 30, [have]) is { } w ? w.Title + " " + Downloads.Short(w) : "");
            True(WindowsStoreQueue.Item("Microsoft.WindowsCalculator_8wek", true, false, 3, 1, 0, 0, [have]) is null, "an app's update");
            True(WindowsStoreQueue.Item("Pub.Forza_8wek", true, false, 6, 1, 1, 100, [have]) is null, "done");
            Eq("Halo Infinite", WindowsStoreQueue.Name("Microsoft.HaloInfinite")); Eq("A game from the Xbox app", WindowsStoreQueue.Name("Microsoft.624F8B84B80"));
        }),
        ("Notifications: seen and put away are remembered across a restart, as fingerprints only", () => In(d =>
        {
            string f = Path.Combine(d, "seen.json");
            var s = new XStream.Core.Config.SeenStore(f);
            Eq(XStream.Core.Config.SeenStore.State.New, s.Of("msg:Sam|1"));
            s.Set(XStream.Core.Config.SeenStore.State.Seen, "msg:Sam|1"); s.Set(XStream.Core.Config.SeenStore.State.Gone, "xinvite:9|");
            s.Set(XStream.Core.Config.SeenStore.State.Seen, "xinvite:9|"); // put away stays put away
            var again = new XStream.Core.Config.SeenStore(f);
            Eq("Seen,New,Gone,New", $"{again.Of("msg:Sam|1")},{again.Of("msg:Sam|2")},{again.Of("xinvite:9|")},{again.Of("xinvite:9|", TimeSpan.Zero)}");
            True(!File.ReadAllText(f).Contains("Sam"), "no names kept");
            File.WriteAllText(f, "{not json"); Eq(XStream.Core.Config.SeenStore.State.New, new XStream.Core.Config.SeenStore(f).Of("msg:Sam|1"));
        })),
        ("Screens: built in or plugged in, by name or by what's lit; full screen is the default everywhere", () => In(d =>
        {
            void Port(string n, bool on) { var p = Directory.CreateDirectory(Path.Combine(d, n)).FullName; File.WriteAllText(Path.Combine(p, "enabled"), on ? "enabled\n" : "disabled\n"); File.WriteAllText(Path.Combine(p, "status"), "connected\n"); }
            Port("card0-eDP-1", true); Port("card0-HDMI-A-1", false); Directory.CreateDirectory(Path.Combine(d, "card0"));
            Eq<bool?>(true, XStream.Core.Native.ScreenKind.Linux(null, d));
            Port("card0-HDMI-A-1", true); Eq<bool?>(null, XStream.Core.Native.ScreenKind.Linux(null, d)); Eq<bool?>(false, XStream.Core.Native.ScreenKind.Linux("HDMI-A-1", d)); Eq<bool?>(true, XStream.Core.Native.ScreenKind.Linux("eDP-1", d));
            Port("card0-eDP-1", false); Eq<bool?>(false, XStream.Core.Native.ScreenKind.Linux("Samsung 55", d));
            True(XStream.Core.Native.ScreenKind.Internal(0x80000000) && XStream.Core.Native.ScreenKind.Internal(11) && !XStream.Core.Native.ScreenKind.Internal(5) && !XStream.Core.Native.ScreenKind.Internal(10), "HDMI and DisplayPort aren't built in");
            var s = XStream.Core.Config.AppSettings.Migrate(new XStream.Core.Config.AppSettings { SettingsVersion = 7, LauncherFullscreen = false });
            True(s.LauncherFullscreen && new XStream.Core.Config.AppSettings().LauncherFullscreen, "once, for everyone");
            True(!XStream.Core.Config.AppSettings.Migrate(s with { LauncherFullscreen = false }).LauncherFullscreen, "a window chosen since is kept");
        })),
        ("Emulator setup: official packages only, one file from a core's archive, and nothing for consoles still on sale", () => In(d =>
        {
            Eq("remote-add --user --if-not-exists flathub https://dl.flathub.org/repo/flathub.flatpakrepo|install --user --noninteractive -y flathub org.ppsspp.PPSSPP", string.Join("|", EmulatorSetup.Steps("flatpak", "org.ppsspp.PPSSPP", false, false).Select(s => string.Join(' ', s.Args))));
            True(EmulatorSetup.Steps("winget", "Cemu.Cemu", true, false).Single().Args.Contains("--exact"), "that package, not one like it");
            Eq("https://buildbot.libretro.com/nightly/windows/x86_64/latest/snes9x_libretro.dll.zip", EmulatorSetup.CoreUrl("snes9x", true, false, System.Runtime.InteropServices.Architecture.X64)!);
            True(EmulatorSetup.CoreUrl("snes9x", true, false, System.Runtime.InteropServices.Architecture.Arm64) is null, "none for it");
            True(EmulatorSetup.Offers().All(o => o.Id is not ("ryujinx" or "eden" or "citron" or "azahar")), "recognised, not offered");
            Eq("Nintendo Switch", Emulation.SystemOf("/r/switch")!.Name);
            Eq("Hollow Knight", AppCatalog.GameTitle("HollowKnight-Win64-Shipping")); Eq("Celeste", AppCatalog.GameTitle("Celeste")); Eq("Portal 2", AppCatalog.GameTitle("portal 2").Replace("portal", "Portal"));
            var apps = new HomeApps(Path.Combine(d, "a.json"));
            apps.Add(new InstalledGame("added:x", "game-x", LocalStore.App, new LocalLaunch(File: "/x"), AddedGame: true)); apps.Rename("added:x", " Game X ");
            var again = new HomeApps(Path.Combine(d, "a.json")).Added.Single(); True(again is { Title: "Game X", AddedGame: true }, "kept");
        })),
        ("Emulators on Linux: AppImages by name, RetroDECK's folders, programs outside Vexel's Flatpak", () =>
        {
            foreach (var (f, name, id) in new[] { ("/h/Applications/pcsx2-Qt.AppImage", "PCSX2", "pcsx2"), ("/h/DuckStation-x64.AppImage", "DuckStation", "duckstation"), ("/h/Cemu.AppImage", "Cemu", "cemu"), ("/h/mGBA.AppImage", "mGBA", "mgba") })
                True(Emulators.IsAppImageOf(f, name, id), f);
            True(!Emulators.IsAppImageOf("/h/Cemuhook.AppImage", "Cemu", "cemu") && !Emulators.IsAppImageOf("/h/Cemu.zip", "Cemu", "cemu"), "others");
            True(Emulators.InRetroDeck("/run/media/deck/SD/retrodeck/roms/snes/a.sfc") && !Emulators.InRetroDeck("/home/deck/Emulation/roms/snes/a.sfc"), "its folders");
            Eq("/usr/lib/libretro/x.so", Emulators.Host("/run/host/usr/lib/libretro/x.so")); Eq("/home/x", Emulators.Host("/home/x"));
        }),
        ("Artwork: Steam's search results", () => Eq(("620", "Portal 2"), RemoteArt.ParseSteam("""{"total":1,"items":[{"id":620,"name":"Portal 2"}]}""").Single())),
    ];
}
