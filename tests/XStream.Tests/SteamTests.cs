using System.Text;
using XStream.Core.Native;
using XStream.Core.Steam;

/// <summary>
/// "Add to Steam" (binary VDF, shortcuts.vdf, app ids, artwork) and when couch mode turns on. Everything runs in
/// temporary folders: the computer's own Steam folder is never touched.
/// </summary>
static class SteamTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    /// <summary>A shortcuts.vdf laid out byte by byte as Steam writes it: one entry, with a tag and odd characters.</summary>
    private static byte[] SampleFile()
    {
        var b = new List<byte>();
        void Type(byte t) => b.Add(t);
        void Str(string s) { b.AddRange(Encoding.UTF8.GetBytes(s)); b.Add(0); }
        void Int(int v) => b.AddRange(BitConverter.GetBytes(v)); // little-endian on every machine .NET runs on here
        Type(0x00); Str("shortcuts");
          Type(0x00); Str("0");
            Type(0x02); Str("appid"); Int(unchecked((int)0xDEADBEEF));
            Type(0x01); Str("AppName"); Str("Café — 日本語 🎮");
            Type(0x01); Str("Exe"); Str("\"C:\\Games\\Other.exe\"");
            Type(0x01); Str("StartDir"); Str("\"C:\\Games\\\"");
            Type(0x01); Str("icon"); Str("");
            Type(0x01); Str("LaunchOptions"); Str("-windowed");
            Type(0x02); Str("IsHidden"); Int(0);
            Type(0x02); Str("LastPlayTime"); Int(-1);
            Type(0x07); Str("Big"); b.AddRange(BitConverter.GetBytes(0x0123456789ABCDEFUL)); // a 64-bit value: kept as it is
            Type(0x00); Str("tags");
              Type(0x01); Str("0"); Str("favorite");
            Type(0x08);
            Type(0x00); Str("empty"); Type(0x08);
          Type(0x08);
        Type(0x08);
        Type(0x08);
        return b.ToArray();
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "vexel-steam-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Binary VDF: a hand-built shortcuts.vdf reads and writes back byte for byte", () =>
        {
            var file = SampleFile();
            var root = BinaryVdf.Read(file);
            var e = root.Map("shortcuts")!.Map("0")!;
            Eq("Café — 日本語 🎮", e.String("appname")); // keys match without regard to case
            Eq(unchecked((int)0xDEADBEEF), e.Int("AppId")!.Value);
            Eq(-1, e.Int("LastPlayTime")!.Value);
            Eq("favorite", e.Map("tags")!.String("0"));
            Eq(0, e.Map("empty")!.Entries.Count);
            True(e["Big"] is VdfRaw { Type: 0x07, Bytes.Length: 8 }, "64-bit value kept raw");
            True(BinaryVdf.Write(root).AsSpan().SequenceEqual(file), "same bytes back");
        }),
        ("Binary VDF: refuses damaged files instead of guessing", () =>
        {
            var file = SampleFile();
            foreach (int cut in new[] { 1, 5, 20, file.Length - 3 })
            {
                bool threw = false;
                try { BinaryVdf.Read(file.AsSpan(0, cut)); } catch (InvalidDataException) { threw = true; }
                True(threw, $"cut at {cut} refused");
            }
            var bad = (byte[])file.Clone();
            bad[file.Length - 2] = 0x08; bad = [.. bad, 0x55]; // junk after the end
            bool junk = false;
            try { BinaryVdf.Read(bad); } catch (InvalidDataException) { junk = true; }
            True(junk, "trailing junk refused");
            bool unknown = false;
            try { BinaryVdf.Read([0x0F, (byte)'k', 0, 0x08]); } catch (InvalidDataException) { unknown = true; }
            True(unknown, "unknown type refused");
            bool nul = false;
            try { new VdfMap()["x"] = "a\0b"; } catch (ArgumentException) { nul = true; }
            True(nul, "a zero character in text refused");
            // An empty root (a brand new file) and one without its final end byte both read.
            Eq(0, BinaryVdf.Read([0x08]).Entries.Count);
            Eq(1, BinaryVdf.Read(file.AsSpan(0, file.Length - 1)).Entries.Count);
        }),
        ("Steam app id: CRC-32 of quoted exe + name, top bit set", () =>
        {
            // The standard CRC-32 check value (zlib, PNG): "123456789" -> CBF43926.
            Eq(0xCBF43926u, SteamShortcuts.Crc32("123456789"u8));
            // Reference values from Python's zlib.crc32 (an independent implementation of the same CRC):
            //   zlib.crc32(b'"C:\\Program Files\\Vexel\\Vexel.exe"Vexel') | 0x80000000 == 3486863024
            Eq(3486863024u, SteamShortcuts.AppId("\"C:\\Program Files\\Vexel\\Vexel.exe\"", "Vexel"));
            // A CRC with the top bit clear (0x6B4BBD9C) gets it set: 0xEB4BBD9C.
            Eq(0xEB4BBD9Cu, SteamShortcuts.AppId("\"/home/deck/Applications/Vexel-x86_64.AppImage\"", "Vexel"));
            Eq(3862881405u, SteamShortcuts.AppId("\"/home/deck/Applications/Vexel-x86_64.AppImage\"", "Halo Infinite"));
            Eq(16954853699912466432UL, SteamShortcuts.GameId(0xEB4BBD9Cu)); // steam://rungameid/ form
        }),
        ("Add to Steam: keeps other entries, no duplicates, .bak kept, artwork named by app id", () =>
        {
            var dir = TempDir();
            try
            {
                var config = Path.Combine(dir, "config");
                Directory.CreateDirectory(config);
                File.WriteAllBytes(Path.Combine(config, "shortcuts.vdf"), SampleFile());
                var exe = OperatingSystem.IsWindows() ? @"C:\Apps\Vexel\Vexel.exe" : "/opt/vexel/Vexel";
                var png = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' };
                var (r1, id) = SteamShortcuts.Add(config, new SteamShortcut("Vexel", exe), new SteamArtwork(Portrait: png, Icon: png));
                Eq(SteamAddResult.Added, r1);
                Eq(SteamShortcuts.AppId("\"" + exe + "\"", "Vexel"), id);
                True(File.ReadAllBytes(Path.Combine(config, "shortcuts.vdf.bak")).AsSpan().SequenceEqual(SampleFile()), "old file kept as .bak");

                var list = BinaryVdf.Read(File.ReadAllBytes(Path.Combine(config, "shortcuts.vdf"))).Map("shortcuts")!;
                Eq(2, list.Entries.Count);
                Eq("Café — 日本語 🎮", list.Map("0")!.String("AppName")); // the other game untouched
                True(list.Map("0")!["Big"] is VdfRaw, "its odd field too");
                var mine = list.Map("1")!;
                Eq("\"" + exe + "\"", mine.String("Exe"));
                Eq("\"" + Path.GetDirectoryName(exe) + "\"", mine.String("StartDir"));
                Eq("", mine.String("LaunchOptions"));
                Eq(unchecked((int)id), mine.Int("appid")!.Value);
                Eq(Path.Combine(config, "grid", $"{id}_icon.png"), mine.String("icon"));
                True(File.Exists(Path.Combine(config, "grid", $"{id}p.png")), "portrait art written");

                // Same program and options again (quotes and spaces differ): updated in place, not added twice.
                var (r2, id2) = SteamShortcuts.Add(config, new SteamShortcut("Vexel (renamed)", "\"" + exe + "\" "));
                Eq(SteamAddResult.Updated, r2);
                Eq(id, id2); // keeps its id, so its artwork still matches
                list = BinaryVdf.Read(File.ReadAllBytes(Path.Combine(config, "shortcuts.vdf"))).Map("shortcuts")!;
                Eq(2, list.Entries.Count);
                Eq("Vexel (renamed)", list.Map("1")!.String("AppName"));

                // Other launch options are another shortcut (a console, a game).
                var (r3, id3) = SteamShortcuts.Add(config, new SteamShortcut("Halo Infinite", exe, "--stream \"Living Room\" --game 9NBLGGH4R315"));
                Eq(SteamAddResult.Added, r3);
                True(id3 != id, "different id");
                list = BinaryVdf.Read(File.ReadAllBytes(Path.Combine(config, "shortcuts.vdf"))).Map("shortcuts")!;
                Eq(3, list.Entries.Count);
                Eq("2", list.Entries[2].Key);
                True(SteamShortcuts.FindDuplicate(list, exe, "--stream \"Living Room\" --game 9NBLGGH4R315") is not null, "found by exe + options");
                True(SteamShortcuts.FindDuplicate(list, exe, "--stream") is null, "other options don't match");
                True(!File.Exists(Path.Combine(config, "shortcuts.vdf.vexel-tmp")), "no temporary file left");
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Add to Steam: a file it can't read is left exactly as it was", () =>
        {
            var dir = TempDir();
            try
            {
                var path = Path.Combine(dir, "shortcuts.vdf");
                byte[] junk = [0x00, (byte)'s', 0, 0x01, (byte)'a', 0, (byte)'b']; // string runs off the end
                File.WriteAllBytes(path, junk);
                bool threw = false;
                try { SteamShortcuts.Add(dir, new SteamShortcut("Vexel", "/opt/vexel/Vexel")); } catch (InvalidDataException) { threw = true; }
                True(threw, "refused");
                True(File.ReadAllBytes(path).AsSpan().SequenceEqual(junk), "unchanged");
                True(!File.Exists(path + ".bak"), "no backup needed");
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Add to Steam: a new file for a new account, every account found, account 0 skipped", () =>
        {
            var root = TempDir();
            try
            {
                foreach (var id in new[] { "0", "12345678", "87654321", "anonymous" }) Directory.CreateDirectory(Path.Combine(root, "userdata", id));
                Eq(2, SteamShortcuts.UserConfigDirs(root).Count);
                string? Env(string k) => k == "XSTREAM_STEAM_ROOT" ? root : null;
                var msg = SteamShortcuts.AddEverywhere(new SteamShortcut("Vexel", "/opt/vexel/Vexel"), env: Env);
                True(msg.StartsWith("Added to Steam (2 Steam accounts).") && msg.Contains("Restart Steam"), msg);
                var again = SteamShortcuts.AddEverywhere(new SteamShortcut("Vexel", "/opt/vexel/Vexel"), env: Env);
                True(again.StartsWith("Already in Steam"), again);
                foreach (var c in SteamShortcuts.UserConfigDirs(root))
                    Eq(1, BinaryVdf.Read(File.ReadAllBytes(Path.Combine(c, "shortcuts.vdf"))).Map("shortcuts")!.Entries.Count);
                string? None(string k) => k == "XSTREAM_STEAM_ROOT" ? Path.Combine(root, "missing") : null;
                True(SteamShortcuts.AddEverywhere(new SteamShortcut("Vexel", "/x"), env: None).Contains("isn't installed"), "no Steam");
            }
            finally { Directory.Delete(root, true); }
        }),
        ("Couch mode: --couch, the setting, Big Picture and Game Mode turn it on; a Deck's desktop doesn't", () =>
        {
            Func<string, string?> Env(params (string k, string v)[] vars) => k => vars.FirstOrDefault(x => x.k == k).v;
            var none = Env();
            Eq(CouchStart.Off, CouchMode.Decide([], false, true, none));
            Eq(CouchStart.CommandLine, CouchMode.Decide(["--couch"], false, false, none));
            Eq(CouchStart.CommandLine, CouchMode.Decide(["--stream", "--COUCH"], false, true, none));
            Eq(CouchStart.Setting, CouchMode.Decide([], true, false, none));
            Eq(CouchStart.BigPicture, CouchMode.Decide([], false, true, Env(("SteamTenfoot", "1"))));
            Eq(CouchStart.BigPicture, CouchMode.Decide([], false, true, Env(("SteamGamepadUI", "1"))));
            Eq(CouchStart.GameMode, CouchMode.Decide([], false, true, Env(("XDG_CURRENT_DESKTOP", "gamescope"))));
            Eq(CouchStart.GameMode, CouchMode.Decide([], false, true, Env(("GAMESCOPE_WAYLAND_DISPLAY", "gamescope-0"))));
            // Turned off: Steam alone doesn't switch it on.
            Eq(CouchStart.Off, CouchMode.Decide([], false, false, Env(("SteamTenfoot", "1"))));
            // A Deck in desktop mode (Steam sets SteamDeck=1 there too; the desktop is KDE).
            Eq(CouchStart.Off, CouchMode.Decide([], false, true, Env(("SteamDeck", "1"), ("XDG_CURRENT_DESKTOP", "KDE"))));
            Eq(CouchStart.Off, CouchMode.Decide([], false, true, Env(("SteamTenfoot", "0"))));
        }),
    ];
}
