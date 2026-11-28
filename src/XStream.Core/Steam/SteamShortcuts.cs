using System.Text;

namespace XStream.Core.Steam;

/// <summary>A non-Steam game for Steam's library: what it's called and how Steam starts it.</summary>
/// <param name="AppName">The name in the library ("Vexel", "Halo Infinite").</param>
/// <param name="ExePath">The program, unquoted (it's quoted when written, as Steam does).</param>
/// <param name="LaunchOptions">Its command line ("--stream \"Living Room\" --game 9NBLGGH4R315"), or "".</param>
public sealed record SteamShortcut(string AppName, string ExePath, string LaunchOptions = "");

/// <summary>Pictures for a shortcut's library entry (PNG bytes; any can be missing).</summary>
/// <param name="Portrait">Library capsule, 600 x 900.</param>
/// <param name="Wide">Wide capsule (recent games, Big Picture), 920 x 430.</param>
/// <param name="Hero">Banner across the top of the game's page, 1920 x 620.</param>
/// <param name="Logo">Transparent logo over the banner.</param>
/// <param name="Icon">Square icon in the library list.</param>
public sealed record SteamArtwork(byte[]? Portrait = null, byte[]? Wide = null, byte[]? Hero = null, byte[]? Logo = null, byte[]? Icon = null);

public enum SteamAddResult { Added, Updated }

/// <summary>
/// Adds Vexel (or a console or game, through its launch options) to Steam as a non-Steam game, the way Steam's own
/// "Add a Non-Steam Game" does: an entry in userdata/&lt;account&gt;/config/shortcuts.vdf for each account that has
/// used Steam on this computer, plus artwork in that folder's grid/. Steam reads the file when it starts, so it
/// shows up after Steam is restarted. The file is never left half-written: the new one goes to a temporary file,
/// is read back to check it, the old one is kept as shortcuts.vdf.bak, and only then is it swapped in.
/// </summary>
public static class SteamShortcuts
{
    /// <summary>
    /// The id Steam gives a non-Steam game: the CRC-32 (the common zlib / IEEE 802.3 one) of the quoted program path
    /// followed straight away by the name, with the top bit set. E.g. for "C:\Vexel\Vexel.exe" named Vexel, the CRC
    /// is taken over the bytes of <c>"C:\Vexel\Vexel.exe"Vexel</c> (UTF-8, quotes included). It names the artwork in
    /// grid/ (&lt;id&gt;p.png and so on) and goes in the entry's "appid" field, stored as a signed 32-bit number.
    /// </summary>
    public static uint AppId(string quotedExe, string appName) =>
        Crc32(Encoding.UTF8.GetBytes(quotedExe + appName)) | 0x80000000u;

    /// <summary>CRC-32 as zlib, PNG and Ethernet use it (reflected polynomial 0xEDB88320, start and end inverted).</summary>
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>The 64-bit id for steam://rungameid/ links and Big Picture: the app id in the top half, 0x02000000 below.</summary>
    public static ulong GameId(uint appId) => ((ulong)appId << 32) | 0x02000000UL;

    /// <summary>A path quoted the way Steam writes it (Exe and StartDir are both quoted).</summary>
    public static string Quote(string path) => "\"" + path.Trim('"') + "\"";

    // ---- Where Steam is -----------------------------------------------------------------------------------

    /// <summary>
    /// Steam's install folders on this computer (those that exist). Windows: the registry's SteamPath, else Program
    /// Files. Linux: ~/.steam/steam, ~/.local/share/Steam, and the Flatpak's folder. macOS: ~/Library/Application
    /// Support/Steam. XSTREAM_STEAM_ROOT (testing) replaces all of them with one folder.
    /// </summary>
    public static IReadOnlyList<string> SteamRoots(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (env("XSTREAM_STEAM_ROOT") is { Length: > 0 } forced) return Directory.Exists(forced) ? [forced] : [];
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            if (WindowsSteamPath() is { } reg) candidates.Add(reg);
            if (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) is { Length: > 0 } pf) candidates.Add(Path.Combine(pf, "Steam"));
        }
        else if (OperatingSystem.IsMacOS())
            candidates.Add(Path.Combine(home, "Library", "Application Support", "Steam"));
        else
        {
            candidates.Add(Path.Combine(home, ".steam", "steam"));
            candidates.Add(Path.Combine(home, ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"));
            candidates.Add(Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"));
        }
        // ~/.steam/steam is usually a link to ~/.local/share/Steam: one folder, counted once.
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        foreach (var c in candidates)
        {
            if (!Directory.Exists(c)) continue;
            string real;
            try { real = new DirectoryInfo(c).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? Path.GetFullPath(c); }
            catch { real = Path.GetFullPath(c); }
            if (seen.Add(real.TrimEnd(Path.DirectorySeparatorChar))) roots.Add(c);
        }
        return roots;
    }

    private static string? WindowsSteamPath()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            return key?.GetValue("SteamPath") is string p && p.Length > 0 ? p.Replace('/', '\\') : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Each Steam account's config folder under a Steam folder (userdata/&lt;account id&gt;/config), created if the
    /// account folder is there but config isn't yet. Account folders are numbers; "0" and anything else are skipped.
    /// </summary>
    public static IReadOnlyList<string> UserConfigDirs(string steamRoot)
    {
        var userdata = Path.Combine(steamRoot, "userdata");
        if (!Directory.Exists(userdata)) return [];
        return Directory.GetDirectories(userdata)
            .Where(d => Path.GetFileName(d) is var id && id != "0" && id.Length > 0 && id.All(char.IsAsciiDigit))
            .Select(d => Path.Combine(d, "config"))
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
    }

    // ---- The file ---------------------------------------------------------------------------------------------

    /// <summary>The "shortcuts" map, made if the file is new or empty.</summary>
    public static VdfMap ShortcutsOf(VdfMap root)
    {
        if (root.Map("shortcuts") is { } m) return m;
        var made = new VdfMap();
        root["shortcuts"] = made;
        return made;
    }

    /// <summary>The existing entry for this program and launch options, if any (the program compared without quotes;
    /// case is ignored on Windows and macOS, whose file names usually ignore it too).</summary>
    public static VdfMap? FindDuplicate(VdfMap shortcuts, string exePath, string launchOptions)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        string exe = exePath.Trim().Trim('"');
        string opts = launchOptions.Trim();
        foreach (var (_, value) in shortcuts.Entries)
            if (value is VdfMap e
                && (e.String("Exe") ?? "").Trim().Trim('"').Equals(exe, cmp)
                && (e.String("LaunchOptions") ?? "").Trim().Equals(opts, StringComparison.Ordinal))
                return e;
        return null;
    }

    /// <summary>
    /// Add (or bring up to date) this shortcut in one account's shortcuts.vdf, and write its artwork into grid/.
    /// Returns whether it was new, and the app id its artwork is named after. Throws if the existing file can't
    /// be read; it's left as it was.
    /// </summary>
    public static (SteamAddResult Result, uint AppId) Add(string configDir, SteamShortcut s, SteamArtwork? art = null)
    {
        lock (Gate) return AddLocked(configDir, s, art);
    }

    /// <summary>One change at a time: two adds at once (Settings and a game) would each miss the other's entry.</summary>
    private static readonly object Gate = new();

    private static (SteamAddResult Result, uint AppId) AddLocked(string configDir, SteamShortcut s, SteamArtwork? art)
    {
        Directory.CreateDirectory(configDir);
        var path = Path.Combine(configDir, "shortcuts.vdf");
        byte[]? before = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var root = before is { Length: > 0 } ? BinaryVdf.Read(before) : new VdfMap();
        var shortcuts = ShortcutsOf(root);

        string exe = Quote(s.ExePath);
        string startDir = Quote(Path.GetDirectoryName(s.ExePath.Trim('"')) ?? "");
        var entry = FindDuplicate(shortcuts, s.ExePath, s.LaunchOptions);
        var result = entry is null ? SteamAddResult.Added : SteamAddResult.Updated;
        uint appId;
        if (entry is null)
        {
            appId = AppId(exe, s.AppName);
            entry = NewEntry(appId);
            // Entries are keyed "0", "1", "2"... in order; take the next free number.
            int next = shortcuts.Entries.Select(e => int.TryParse(e.Key, out int n) ? n + 1 : 0).DefaultIfEmpty(0).Max();
            shortcuts.Entries.Add(new(next.ToString(System.Globalization.CultureInfo.InvariantCulture), entry));
        }
        else appId = entry.Int("appid") is int id ? unchecked((uint)id) : AppId(exe, s.AppName);

        var grid = Path.Combine(configDir, "grid");
        string iconPath = art?.Icon is not null ? Path.Combine(grid, $"{appId}_icon.png") : entry.String("icon") ?? "";
        entry["appid"] = unchecked((int)appId);
        entry["AppName"] = s.AppName;
        entry["Exe"] = exe;
        entry["StartDir"] = startDir;
        entry["icon"] = iconPath;
        entry["LaunchOptions"] = s.LaunchOptions.Trim();

        WriteSafely(path, root, before);
        if (art is not null) WriteArtwork(grid, appId, art);
        return (result, appId);
    }

    /// <summary>A new entry with every field Steam's own dialog writes, in its order.</summary>
    private static VdfMap NewEntry(uint appId)
    {
        var e = new VdfMap();
        e["appid"] = unchecked((int)appId);
        e["AppName"] = "";
        e["Exe"] = "";
        e["StartDir"] = "";
        e["icon"] = "";
        e["ShortcutPath"] = "";
        e["LaunchOptions"] = "";
        e["IsHidden"] = 0;
        e["AllowDesktopConfig"] = 1;
        e["AllowOverlay"] = 1;
        e["OpenVR"] = 0;
        e["Devkit"] = 0;
        e["DevkitGameID"] = "";
        e["DevkitOverrideAppID"] = 0;
        e["LastPlayTime"] = 0;
        e["FlatpakAppID"] = "";
        e["tags"] = new VdfMap();
        return e;
    }

    /// <summary>Temp file, read it back and compare, keep the old one as .bak, then swap the new one in.</summary>
    private static void WriteSafely(string path, VdfMap root, byte[]? before)
    {
        var bytes = BinaryVdf.Write(root);
        // Read back what we're about to write: it must parse and say the same thing again.
        if (!BinaryVdf.Write(BinaryVdf.Read(bytes)).AsSpan().SequenceEqual(bytes))
            throw new InvalidDataException("The new shortcuts file didn't read back the same; nothing was changed.");
        var tmp = path + ".vexel-tmp";
        File.WriteAllBytes(tmp, bytes);
        try
        {
            if (!File.ReadAllBytes(tmp).AsSpan().SequenceEqual(bytes)) throw new IOException("The new shortcuts file didn't save properly; nothing was changed.");
            if (before is not null) File.WriteAllBytes(path + ".bak", before);
            File.Move(tmp, path, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    /// <summary>The grid/ file names Steam looks for: &lt;id&gt;p (portrait), &lt;id&gt; (wide), _hero, _logo, and the icon.</summary>
    public static void WriteArtwork(string gridDir, uint appId, SteamArtwork art)
    {
        Directory.CreateDirectory(gridDir);
        void Put(string name, byte[]? png)
        {
            if (png is not { Length: > 0 }) return;
            var file = Path.Combine(gridDir, name + ".png");
            File.WriteAllBytes(file + ".vexel-tmp", png);
            File.Move(file + ".vexel-tmp", file, overwrite: true);
            // A .jpg of the same name (from an earlier tool) would win over ours; Steam picks either.
            var jpg = Path.Combine(gridDir, name + ".jpg");
            if (File.Exists(jpg)) File.Delete(jpg);
        }
        Put($"{appId}p", art.Portrait);
        Put($"{appId}", art.Wide);
        Put($"{appId}_hero", art.Hero);
        Put($"{appId}_logo", art.Logo);
        Put($"{appId}_icon", art.Icon);
    }

    /// <summary>
    /// Add a shortcut for every Steam account on this computer. Returns a short line for the user, e.g.
    /// "Added to Steam (2 accounts). Restart Steam to see it."; problems are reported, not thrown.
    /// </summary>
    public static string AddEverywhere(SteamShortcut s, SteamArtwork? art = null, Func<string, string?>? env = null)
    {
        var roots = SteamRoots(env);
        if (roots.Count == 0) return "Steam isn't installed on this computer (or Vexel can't find it).";
        var configs = roots.SelectMany(UserConfigDirs).ToList();
        if (configs.Count == 0) return "Sign in to Steam once on this computer, then try again.";
        int added = 0, updated = 0;
        var problems = new List<string>();
        foreach (var dir in configs)
        {
            try
            {
                var (result, _) = Add(dir, s, art);
                if (result == SteamAddResult.Added) added++; else updated++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                problems.Add(ex is InvalidDataException ? "a shortcuts file Vexel couldn't read was left alone" : ex.Message);
            }
        }
        if (added + updated == 0) return "Couldn't add it to Steam: " + problems[0] + ".";
        int n = added + updated;
        string accounts = n > 1 ? $" ({n} Steam accounts)" : "";
        string what = added == 0 ? $"Already in Steam{accounts}: brought up to date." : $"Added to Steam{accounts}.";
        return what + " Restart Steam to see it." + (problems.Count > 0 ? $" One account was skipped: {problems[0]}." : "");
    }
}
