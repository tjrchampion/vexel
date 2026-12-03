using System.Text.RegularExpressions;

namespace XStream.Core.Local;

/// <summary>A console or computer games were made for, and what plays them here.</summary>
/// <param name="Name">As it's shown ("Super Nintendo").</param>
/// <param name="Folders">What its folder of games is called (EmuDeck's, RetroBat's, ES-DE's and RetroArch's names).</param>
/// <param name="Extensions">Its games' files.</param>
/// <param name="Art">Its set in the libretro thumbnails collection.</param>
/// <param name="Cores">RetroArch cores that play it, best first.</param>
/// <param name="Programs">Emulators of its own that play it, tried before RetroArch.</param>
public sealed record EmulatedSystem(string Name, string[] Folders, string[] Extensions, string Art, string[] Cores, string[] Programs);

/// <summary>A game file found, and how it would be played (null: nothing here plays it).</summary>
public sealed record RomGame(string Path, string Title, EmulatedSystem System, LocalLaunch? Launch, string? Program);

/// <summary>
/// Emulated games: the files in your own folders, by system, and the emulators installed here that play them. Vexel comes
/// with no emulators and no games. Only reads folders you've added, and the ones EmuDeck, RetroDECK and RetroBat make.
/// </summary>
public static partial class Emulation
{
    private const int MostFiles = 20_000;
    private static readonly string[] Zips = [".zip", ".7z"];

    public static readonly IReadOnlyList<EmulatedSystem> Systems =
    [
        new("NES", ["nes", "famicom", "Nintendo - Nintendo Entertainment System"], [".nes", ".unf", ".unif", .. Zips], "Nintendo_-_Nintendo_Entertainment_System", ["mesen", "nestopia", "fceumm"], []),
        new("Super Nintendo", ["snes", "sfc", "snesna", "Nintendo - Super Nintendo Entertainment System"], [".sfc", ".smc", ".fig", ".swc", .. Zips], "Nintendo_-_Super_Nintendo_Entertainment_System", ["snes9x", "bsnes", "mesen-s"], []),
        new("Nintendo 64", ["n64", "Nintendo - Nintendo 64"], [".z64", ".n64", ".v64", .. Zips], "Nintendo_-_Nintendo_64", ["mupen64plus_next", "parallel_n64"], []),
        new("GameCube", ["gc", "gamecube", "ngc", "Nintendo - GameCube"], [".iso", ".rvz", ".gcz", ".gcm", ".ciso", ".m3u"], "Nintendo_-_GameCube", ["dolphin"], ["dolphin"]),
        new("Wii", ["wii", "Nintendo - Wii"], [".iso", ".rvz", ".wbfs", ".wad", ".gcz", ".m3u"], "Nintendo_-_Wii", ["dolphin"], ["dolphin"]),
        new("Wii U", ["wiiu", "Nintendo - Wii U"], [".wua", ".wud", ".wux", ".rpx"], "Nintendo_-_Wii_U", [], ["cemu"]),
        new("Nintendo Switch", ["switch", "nx", "Nintendo - Nintendo Switch"], [".nsp", ".xci"], "Nintendo_-_Nintendo_Switch", [], ["ryujinx", "eden", "citron"]),
        new("Nintendo 3DS", ["n3ds", "3ds", "Nintendo - Nintendo 3DS"], [".3ds", ".cci", ".cxi"], "Nintendo_-_Nintendo_3DS", [], ["azahar"]),
        new("Game Boy", ["gb", "gameboy", "Nintendo - Game Boy"], [".gb", .. Zips], "Nintendo_-_Game_Boy", ["gambatte", "mgba", "sameboy"], ["mgba"]),
        new("Game Boy Color", ["gbc", "Nintendo - Game Boy Color"], [".gbc", .. Zips], "Nintendo_-_Game_Boy_Color", ["gambatte", "mgba", "sameboy"], ["mgba"]),
        new("Game Boy Advance", ["gba", "Nintendo - Game Boy Advance"], [".gba", .. Zips], "Nintendo_-_Game_Boy_Advance", ["mgba", "vbam", "gpsp"], ["mgba"]),
        new("Nintendo DS", ["nds", "ds", "Nintendo - Nintendo DS"], [".nds", .. Zips], "Nintendo_-_Nintendo_DS", ["melondsds", "melonds", "desmume"], ["melonds"]),
        new("Master System", ["mastersystem", "sms", "Sega - Master System - Mark III"], [".sms", .. Zips], "Sega_-_Master_System_-_Mark_III", ["genesis_plus_gx", "picodrive"], []),
        new("Mega Drive", ["megadrive", "genesis", "md", "Sega - Mega Drive - Genesis"], [".md", ".gen", ".smd", ".bin", .. Zips], "Sega_-_Mega_Drive_-_Genesis", ["genesis_plus_gx", "picodrive", "blastem"], []),
        new("Mega-CD", ["megacd", "segacd", "Sega - Mega-CD - Sega CD"], [".chd", ".cue", ".m3u", ".iso"], "Sega_-_Mega-CD_-_Sega_CD", ["genesis_plus_gx", "picodrive"], []),
        new("32X", ["sega32x", "32x", "Sega - 32X"], [".32x", .. Zips], "Sega_-_32X", ["picodrive"], []),
        new("Saturn", ["saturn", "Sega - Saturn"], [".chd", ".cue", ".m3u", ".iso", ".mds"], "Sega_-_Saturn", ["mednafen_saturn", "kronos", "yabasanshiro"], []),
        new("Dreamcast", ["dreamcast", "dc", "Sega - Dreamcast"], [".chd", ".gdi", ".cdi", ".cue", ".m3u"], "Sega_-_Dreamcast", ["flycast"], ["flycast"]),
        new("Game Gear", ["gamegear", "gg", "Sega - Game Gear"], [".gg", .. Zips], "Sega_-_Game_Gear", ["genesis_plus_gx"], []),
        new("PlayStation", ["psx", "ps1", "playstation", "Sony - PlayStation"], [".chd", ".cue", ".m3u", ".pbp", ".iso", ".ecm"], "Sony_-_PlayStation", ["swanstation", "mednafen_psx_hw", "mednafen_psx", "pcsx_rearmed"], ["duckstation"]),
        new("PlayStation 2", ["ps2", "Sony - PlayStation 2"], [".iso", ".chd", ".cso", ".gz", ".zso"], "Sony_-_PlayStation_2", ["pcsx2", "play"], ["pcsx2"]),
        new("PSP", ["psp", "Sony - PlayStation Portable"], [".iso", ".cso", ".chd", ".pbp"], "Sony_-_PlayStation_Portable", ["ppsspp"], ["ppsspp"]),
        new("Xbox (original)", ["xbox", "Microsoft - Xbox"], [".iso", ".xiso"], "Microsoft_-_Xbox", [], ["xemu"]),
        new("Arcade", ["arcade", "mame", "fbneo", "MAME", "FBNeo - Arcade Games"], [".zip", ".7z"], "FBNeo_-_Arcade_Games", ["fbneo", "mame", "mame2003_plus"], []),
        new("Neo Geo", ["neogeo", "SNK - Neo Geo"], [".zip", ".7z", ".neo"], "SNK_-_Neo_Geo", ["fbneo", "geolith"], []),
        new("Neo Geo Pocket", ["ngp", "ngpc", "SNK - Neo Geo Pocket Color"], [".ngp", ".ngc", .. Zips], "SNK_-_Neo_Geo_Pocket_Color", ["mednafen_ngp", "race"], []),
        new("PC Engine", ["pcengine", "tg16", "turbografx16", "NEC - PC Engine - TurboGrafx 16"], [".pce", .. Zips], "NEC_-_PC_Engine_-_TurboGrafx_16", ["mednafen_pce", "mednafen_pce_fast"], []),
        new("Atari 2600", ["atari2600", "Atari - 2600"], [".a26", ".bin", .. Zips], "Atari_-_2600", ["stella", "stella2014"], []),
        new("Atari 7800", ["atari7800", "Atari - 7800"], [".a78", .. Zips], "Atari_-_7800", ["prosystem"], []),
        new("Atari Lynx", ["lynx", "atarilynx", "Atari - Lynx"], [".lnx", .. Zips], "Atari_-_Lynx", ["handy", "mednafen_lynx"], []),
        new("WonderSwan", ["wonderswan", "wonderswancolor", "Bandai - WonderSwan Color"], [".ws", ".wsc", .. Zips], "Bandai_-_WonderSwan_Color", ["mednafen_wswan"], []),
        new("Commodore 64", ["c64", "Commodore - 64"], [".d64", ".t64", ".crt", ".prg", ".tap", ".m3u", .. Zips], "Commodore_-_64", ["vice_x64sc", "vice_x64"], []),
        new("Amiga", ["amiga", "Commodore - Amiga"], [".adf", ".hdf", ".lha", ".ipf", ".m3u"], "Commodore_-_Amiga", ["puae"], []),
        new("ZX Spectrum", ["zxspectrum", "Sinclair - ZX Spectrum"], [".tzx", ".tap", ".z80", ".sna", .. Zips], "Sinclair_-_ZX_Spectrum", ["fuse"], []),
        new("3DO", ["3do", "The 3DO Company - 3DO"], [".chd", ".cue", ".iso"], "The_3DO_Company_-_3DO", ["opera"], []),
    ];

    /// <summary>The system a folder is for, by its name (null: not one).</summary>
    public static EmulatedSystem? SystemOf(string folder)
    {
        string name = Path.GetFileName(folder.TrimEnd('/', '\\'));
        return Systems.FirstOrDefault(s => s.Folders.Contains(name, StringComparer.OrdinalIgnoreCase) || s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The folders EmuDeck, RetroDECK and RetroBat keep games in, when they're here (the Deck's SD card too).</summary>
    public static IReadOnlyList<string> KnownRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<string> { Path.Combine(home, "Emulation", "roms"), Path.Combine(home, "retrodeck", "roms"), Path.Combine(home, "RetroDECK", "roms") };
        if (OperatingSystem.IsWindows())
            foreach (var d in Drives()) { list.Add(Path.Combine(d, "Emulation", "roms")); list.Add(Path.Combine(d, "RetroBat", "roms")); }
        if (OperatingSystem.IsLinux())
            foreach (var media in new[] { "/run/media", "/run/media/" + Environment.UserName, "/run/media/deck" })
                try { if (Directory.Exists(media)) foreach (var d in Directory.GetDirectories(media)) { list.Add(Path.Combine(d, "Emulation", "roms")); list.Add(Path.Combine(d, "retrodeck", "roms")); } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return list.Where(Directory.Exists).Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> Drives()
    {
        try { return DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady).Select(d => d.RootDirectory.FullName).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Every game in these folders: each folder inside named for a system, or a folder that's itself one.</summary>
    public static IReadOnlyList<RomGame> Scan(IEnumerable<string> roots, Emulators emulators)
    {
        var list = new List<RomGame>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> folders;
            try { folders = SystemOf(root) is not null ? [root] : Directory.GetDirectories(root); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var folder in folders)
                if (SystemOf(folder) is { } system && seen.Add(Path.GetFullPath(folder)))
                    list.AddRange(InFolder(folder, system, emulators));
        }
        return list;
    }

    private static IEnumerable<RomGame> InFolder(string folder, EmulatedSystem system, Emulators emulators)
    {
        var files = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }))
            {
                if (system.Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith('.')) files.Add(f);
                if (files.Count >= MostFiles) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // A disc's own list stands for the files it names.
        var part = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".m3u" or ".cue" or ".gdi").ToList())
            try { foreach (var named in Named(File.ReadAllText(f))) part.Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(f)!, named))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        var launch = emulators.For(system);
        // The same game from several regions, or several discs, is listed once.
        return files.Where(f => !part.Contains(Path.GetFullPath(f))).Where(f => !BiosFile().IsMatch(Path.GetFileName(f)))
            .GroupBy(f => Xbox.GameLibrary.NameKey(Title(f)) is { Length: > 0 } k ? k : f)
            .Select(g => g.OrderBy(Preference).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).First())
            .Select(f => (File: f, By: launch ?? emulators.RetroDeck(f)))
            .Select(f => new RomGame(f.File, Title(f.File), system, f.By?.Launch(f.File), f.By?.Name));
    }

    /// <summary>The files a .m3u, .cue or .gdi names. Public for tests.</summary>
    public static IEnumerable<string> Named(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            string l = raw.Trim();
            if (l.Length == 0 || l[0] == '#') continue;
            if (CueFile().Match(l) is { Success: true } c) yield return c.Groups[1].Value;
            else if (GdiTrack().Match(l) is { Success: true } g) yield return g.Groups[1].Success ? g.Groups[1].Value : g.Groups[2].Value;
            else if (Path.HasExtension(l) && !l.StartsWith("REM ", StringComparison.Ordinal) && !l.StartsWith("TRACK ", StringComparison.Ordinal) && !l.StartsWith("INDEX ", StringComparison.Ordinal)) yield return l;
        }
    }

    /// <summary>"Legend of Zelda, The - A Link to the Past (USA) [!].sfc" → "The Legend of Zelda: A Link to the Past". Public for tests.</summary>
    public static string Title(string path)
    {
        string t = Tags().Replace(Path.GetFileNameWithoutExtension(path), " ").Replace('_', ' ').Trim();
        var m = Article().Match(t);
        if (m.Success) t = m.Groups[2].Value + " " + m.Groups[1].Value + m.Groups[3].Value;
        t = t.Replace(" - ", ": ");
        t = string.Join(' ', t.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length > 0 ? t : Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>Which copy of a game to list: lists of discs, then your part of the world (as far as names say), not betas.</summary>
    private static int Preference(string f)
    {
        string n = Path.GetFileName(f);
        bool Has(string s) => n.Contains(s, StringComparison.OrdinalIgnoreCase);
        int p = Has("(World)") ? 1 : Has("USA") ? 2 : Has("Europe") ? 3 : Has("Japan") ? 6 : 4;
        if (Has("Beta") || Has("Proto") || Has("Demo") || Has("Hack") || Has("Sample")) p += 20;
        if (Path.GetExtension(f).Equals(".m3u", StringComparison.OrdinalIgnoreCase)) p -= 10;
        return p;
    }

    /// <summary>Where its box is pictured: the libretro thumbnails collection, by the file's own name.</summary>
    public static IReadOnlyList<string> ArtUrls(RomGame g)
    {
        string name = Forbidden().Replace(Path.GetFileNameWithoutExtension(g.Path), "_");
        string b = "https://raw.githubusercontent.com/libretro-thumbnails/" + g.System.Art + "/master/";
        return [b + "Named_Boxarts/" + Uri.EscapeDataString(name) + ".png", b + "Named_Titles/" + Uri.EscapeDataString(name) + ".png"];
    }

    [GeneratedRegex(@"\s*[\(\[][^\)\]]*[\)\]]")] private static partial Regex Tags();
    [GeneratedRegex(@"^(.+?), (The|A|An|Le|La|Les|Der|Die|Das)\b(.*)$")] private static partial Regex Article();
    [GeneratedRegex("^FILE\\s+\"?(.+?)\"?\\s+(?:BINARY|WAVE|MP3|MOTOROLA|AIFF)", RegexOptions.IgnoreCase)] private static partial Regex CueFile();
    [GeneratedRegex("^\\d+\\s+\\d+\\s+\\d+\\s+\\d+\\s+(?:\"([^\"]+)\"|(\\S+))\\s+\\d+$")] private static partial Regex GdiTrack();
    [GeneratedRegex("[&*/:`<>?\\\\|\"]")] private static partial Regex Forbidden();
    [GeneratedRegex(@"^(\[BIOS\]|neogeo\.zip$|scph|bios)", RegexOptions.IgnoreCase)] private static partial Regex BiosFile();
}

/// <summary>An emulator that can play a system's games.</summary>
public sealed record Emulator(string Name, Func<string, LocalLaunch> Launch);

/// <summary>The emulators installed on this computer.</summary>
public sealed class Emulators
{
    private sealed record Kind(string Id, string Name, string[] Args, string[] Windows, string[] Mac, string[] Linux, string Flatpak);

    private static readonly Kind[] Kinds =
    [
        new("retroarch", "RetroArch", [], ["RetroArch-Win64/retroarch.exe", "RetroArch/retroarch.exe"], ["RetroArch.app/Contents/MacOS/RetroArch"], ["retroarch"], "org.libretro.RetroArch"),
        new("dolphin", "Dolphin", ["-b", "-e", "{rom}"], ["Dolphin-x64/Dolphin.exe", "Dolphin/Dolphin.exe", "dolphin-emu/Dolphin.exe"], ["Dolphin.app/Contents/MacOS/Dolphin"], ["dolphin-emu"], "org.DolphinEmu.dolphin-emu"),
        new("pcsx2", "PCSX2", ["-batch", "-fullscreen", "--", "{rom}"], ["PCSX2/pcsx2-qt.exe", "PCSX2-Qt/pcsx2-qt.exe", "PCSX2/pcsx2-qtx64.exe"], ["PCSX2.app/Contents/MacOS/PCSX2"], ["pcsx2-qt", "pcsx2"], "net.pcsx2.PCSX2"),
        new("ppsspp", "PPSSPP", ["--fullscreen", "{rom}"], ["PPSSPP/PPSSPPWindows64.exe"], ["PPSSPPSDL.app/Contents/MacOS/PPSSPPSDL", "PPSSPP.app/Contents/MacOS/PPSSPPSDL"], ["PPSSPPSDL", "ppsspp"], "org.ppsspp.PPSSPP"),
        new("duckstation", "DuckStation", ["-batch", "-fullscreen", "--", "{rom}"], ["duckstation/duckstation-qt-x64-ReleaseLTCG.exe", "DuckStation/duckstation-qt-x64-ReleaseLTCG.exe"], ["DuckStation.app/Contents/MacOS/DuckStation"], ["duckstation-qt"], "org.duckstation.DuckStation"),
        new("cemu", "Cemu", ["-f", "-g", "{rom}"], ["cemu/Cemu.exe", "Cemu/Cemu.exe"], ["Cemu.app/Contents/MacOS/Cemu"], ["cemu"], "info.cemu.Cemu"),
        new("xemu", "xemu", ["-full-screen", "-dvd_path", "{rom}"], ["xemu/xemu.exe"], ["xemu.app/Contents/MacOS/xemu"], ["xemu"], "app.xemu.xemu"),
        new("flycast", "Flycast", ["{rom}"], ["flycast/flycast.exe", "Flycast/flycast.exe"], ["Flycast.app/Contents/MacOS/Flycast"], ["flycast"], "org.flycast.Flycast"),
        new("mgba", "mGBA", ["-f", "{rom}"], ["mGBA/mGBA.exe"], ["mGBA.app/Contents/MacOS/mGBA"], ["mgba-qt"], "io.mgba.mGBA"),
        new("melonds", "melonDS", ["-f", "{rom}"], ["melonDS/melonDS.exe"], ["melonDS.app/Contents/MacOS/melonDS"], ["melonDS"], "net.kuribo64.melonDS"),
        // Recognised when you have them; Vexel doesn't offer to get them.
        new("ryujinx", "Ryujinx", ["--fullscreen", "{rom}"], ["Ryujinx/Ryujinx.exe", "publish/Ryujinx.exe", "Ryujinx/publish/Ryujinx.exe"], ["Ryujinx.app/Contents/MacOS/Ryujinx"], ["Ryujinx", "ryujinx", "publish/Ryujinx", "publish/Ryujinx.sh"], "io.github.ryubing.Ryujinx"),
        new("eden", "Eden", ["-f", "-g", "{rom}"], ["Eden/eden.exe", "eden/eden.exe"], ["eden.app/Contents/MacOS/eden"], ["eden"], "dev.eden_emu.eden"),
        new("citron", "Citron", ["-f", "-g", "{rom}"], ["Citron/citron.exe", "citron/citron.exe"], ["citron.app/Contents/MacOS/citron"], ["citron"], "org.citron_emu.citron"),
        new("azahar", "Azahar", ["-f", "{rom}"], ["Azahar/azahar.exe", "azahar/azahar.exe"], ["azahar.app/Contents/MacOS/azahar", "Azahar.app/Contents/MacOS/azahar"], ["azahar"], "org.azahar_emu.Azahar"),
    ];

    /// <summary>Found: the kind, the program, and what comes before its arguments ("flatpak run …").</summary>
    private readonly Dictionary<string, (Kind Kind, string File, string[] Before)> _found = [];
    private readonly List<string> _cores;
    private readonly string _coreEnding;

    /// <summary>It's installed (by its short name).</summary>
    public bool Has(string id) => _found.ContainsKey(id);
    public bool HasRetroArch => Has("retroarch");
    /// <summary>Where RetroArch keeps its cores, to put more there (null: can't tell).</summary>
    public string? CoreHome
    {
        get
        {
            if (!_found.TryGetValue("retroarch", out var ra)) return null;
            if (OperatingSystem.IsWindows()) return Path.Combine(Path.GetDirectoryName(ra.File)!, "cores");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS()) return Path.Combine(home, "Library", "Application Support", "RetroArch", "cores");
            return ra.Before.Length > 0 ? Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "cores") : Path.Combine(home, ".config", "retroarch", "cores");
        }
    }

    /// <summary>What's installed, by name.</summary>
    public IReadOnlyList<string> Names => _found.Values.Select(f => f.Kind.Name).ToList();

    /// <param name="folders">Where programs are (null: this computer's usual places).</param>
    /// <param name="cores">Folders of RetroArch cores (null: the usual places).</param>
    public Emulators(IReadOnlyList<string>? folders = null, IReadOnlyList<string>? cores = null, Func<string, bool>? flatpak = null)
    {
        _coreEnding = OperatingSystem.IsWindows() ? "_libretro.dll" : OperatingSystem.IsMacOS() ? "_libretro.dylib" : "_libretro.so";
        var places = folders ?? Places();
        flatpak ??= HasFlatpak;
        foreach (var k in Kinds)
        {
            string[] names = OperatingSystem.IsWindows() ? k.Windows : OperatingSystem.IsMacOS() ? k.Mac : k.Linux;
            string? file = places.SelectMany(p => names.Select(n => Path.Combine(p, n.Replace('/', Path.DirectorySeparatorChar)))).FirstOrDefault(File.Exists);
            if (file is null && OperatingSystem.IsMacOS()) file = Versioned(places, names);
            if (file is null && OperatingSystem.IsWindows()) // a package folder has the program itself at its top
                file = places.Where(p => p.Contains(@"\WinGet\Packages\", StringComparison.OrdinalIgnoreCase)).SelectMany(p => names.Select(n => Path.Combine(p, n[(n.LastIndexOf('/') + 1)..]))).FirstOrDefault(File.Exists);
            if (file is not null) _found[k.Id] = (k, Host(file), []);
            else if (OperatingSystem.IsLinux() && AppImage(places, k) is { } image) _found[k.Id] = (k, image, []);
            else if (OperatingSystem.IsLinux() && flatpak(k.Flatpak)) _found[k.Id] = (k, "flatpak", ["run", k.Flatpak]);
        }
        _retroDeck = OperatingSystem.IsLinux() && flatpak(RetroDeckId);
        _cores = [.. cores ?? CoreFolders(_found.TryGetValue("retroarch", out var ra) ? ra.File : null)];
    }

    /// <summary>What plays this system here; null: nothing does.</summary>
    public Emulator? For(EmulatedSystem s)
    {
        foreach (var id in s.Programs)
            if (_found.TryGetValue(id, out var f))
                return new(f.Kind.Name, rom => new LocalLaunch(File: f.File, Args: [.. f.Before, .. f.Kind.Args.Select(a => a == "{rom}" ? rom : a)], WorkDir: f.Before.Length == 0 ? Path.GetDirectoryName(f.File) : null));
        if (!_found.TryGetValue("retroarch", out var ra)) return null;
        foreach (var core in s.Cores)
            foreach (var dir in _cores)
                if (Path.Combine(dir, core + _coreEnding) is var here && File.Exists(here) && Host(here) is var path)
                    return new("RetroArch", rom => new LocalLaunch(File: ra.File, Args: [.. ra.Before, "-f", "-L", path, rom], WorkDir: ra.Before.Length == 0 ? Path.GetDirectoryName(ra.File) : null));
        return null;
    }

    /// <summary>"RetroArch, or PCSX2": what would play it.</summary>
    public static string Suggest(EmulatedSystem s)
    {
        var names = s.Programs.Select(p => Kinds.First(k => k.Id == p).Name).ToList();
        if (s.Cores.Length > 0) names.Add($"RetroArch (with its {s.Cores[0]} core)");
        return string.Join(" or ", names);
    }

    private const string RetroDeckId = "net.retrodeck.retrodeck";
    private readonly bool _retroDeck;

    /// <summary>RetroDECK, which brings its own emulators, for a game in its own folders.</summary>
    public Emulator? RetroDeck(string rom) => _retroDeck && InRetroDeck(rom)
        ? new("RetroDECK", r => new LocalLaunch(File: "flatpak", Args: ["run", RetroDeckId, r])) : null;

    /// <summary>Public for tests.</summary>
    public static bool InRetroDeck(string rom) => rom.Contains("/retrodeck/roms/", StringComparison.OrdinalIgnoreCase);

    /// <summary>"PCSX2-v2.2.app": a Mac app with its version in its name.</summary>
    private static string? Versioned(IReadOnlyList<string> places, string[] names)
    {
        foreach (var p in places.Where(Directory.Exists))
            foreach (var n in names.Where(n => n.Contains(".app/", StringComparison.Ordinal)))
            {
                string app = n[..n.IndexOf(".app/", StringComparison.Ordinal)], rest = n[(app.Length + 5)..];
                try
                {
                    foreach (var dir in Directory.GetDirectories(p, app + "*.app").Order(StringComparer.Ordinal).Reverse())
                        if (Path.GetFileNameWithoutExtension(dir) is var name && name.Length > app.Length && name[app.Length] is '-' or ' ' or '_' && Path.Combine(dir, rest) is var file && File.Exists(file)) return file;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        return null;
    }

    /// <summary>EmuDeck's way on Linux: pcsx2-Qt.AppImage, DuckStation-x64.AppImage… Public for tests.</summary>
    public static bool IsAppImageOf(string file, string name, string id)
    {
        if (!file.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase)) return false;
        string n = Path.GetFileNameWithoutExtension(file);
        return new[] { name, id }.Any(x => n.StartsWith(x, StringComparison.OrdinalIgnoreCase) && (n.Length == x.Length || !char.IsLetter(n[x.Length])));
    }

    private static string? AppImage(IReadOnlyList<string> places, Kind k)
    {
        foreach (var p in places)
        {
            if (p.StartsWith("/usr/", StringComparison.Ordinal) || p.StartsWith("/run/host/", StringComparison.Ordinal)) continue; // programs, not downloads
            try { if (Directory.Exists(p) && Directory.EnumerateFiles(p).Where(f => IsAppImageOf(f, k.Name, k.Id)).Order(StringComparer.Ordinal).LastOrDefault() is { } f) return f; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Inside Vexel's Flatpak the system's own files are under /run/host, but programs are started outside it. Public for tests.</summary>
    public static string Host(string path) => path.StartsWith("/run/host/usr/", StringComparison.Ordinal) ? path["/run/host".Length..] : path;
    private static string InSandbox(string path) => LocalPaths.InFlatpak ? "/run/host" + path : path;

    private static List<string> Places()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            list.AddRange([Path.Combine(roaming, "EmuDeck", "Emulators"), roaming, local, Path.Combine(local, "Programs"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)]);
            foreach (var d in new[] { "C:\\", "D:\\", "E:\\" }) list.AddRange([d, Path.Combine(d, "Emulators"), Path.Combine(d, "Emulation", "tools"), Path.Combine(d, "RetroBat", "emulators")]);
            list.Add(Path.Combine(home, "scoop", "apps"));
            // winget's programs without an installer: …\WinGet\Packages\<package>\ with the program inside, or a folder down.
            string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            try { if (Directory.Exists(packages)) foreach (var p in Directory.GetDirectories(packages)) list.AddRange([p, .. Directory.GetDirectories(p)]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        else if (OperatingSystem.IsMacOS()) list.AddRange(["/Applications", Path.Combine(home, "Applications")]);
        else list.AddRange([InSandbox("/usr/bin"), InSandbox("/usr/local/bin"), InSandbox("/usr/games"), Path.Combine(home, ".local", "bin"), Path.Combine(home, "Applications")]);
        foreach (var root in Steam.SteamShortcuts.SteamRoots()) foreach (var lib in SteamLibrary.LibraryFolders(root)) list.Add(Path.Combine(lib, "steamapps", "common"));
        return list;
    }

    private static IEnumerable<string> CoreFolders(string? retroArch)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (retroArch is not null && Path.IsPathFullyQualified(retroArch)) yield return Path.Combine(Path.GetDirectoryName(retroArch)!, "cores");
        if (OperatingSystem.IsMacOS()) yield return Path.Combine(home, "Library", "Application Support", "RetroArch", "cores");
        if (OperatingSystem.IsWindows()) yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RetroArch", "cores");
        if (!OperatingSystem.IsLinux()) yield break;
        yield return Path.Combine(home, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "cores");
        yield return Path.Combine(home, ".config", "retroarch", "cores");
        foreach (var d in new[] { "/usr/lib/libretro", "/usr/lib/x86_64-linux-gnu/libretro", "/usr/lib64/libretro" }) yield return InSandbox(d);
    }

    // Its menu entry is what Vexel's own Flatpak can see of it.
    private static bool HasFlatpak(string id) => Directory.Exists("/var/lib/flatpak/app/" + id) || File.Exists($"/var/lib/flatpak/exports/share/applications/{id}.desktop")
        || File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "flatpak", "exports", "share", "applications", id + ".desktop"))
        || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "flatpak", "app", id));
}
