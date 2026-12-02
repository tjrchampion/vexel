using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace XStream.Core.Local;

/// <summary>One program in Windows' installed programs list (the Uninstall keys in the registry).</summary>
public sealed record UninstallEntry(string Key, string? Name, string? Publisher, string? InstallLocation, string? UninstallString, string? Icon);

/// <summary>
/// Games from the Windows launchers that list their games among Windows' installed programs: Ubisoft Connect ("Uplay
/// Install N"), Amazon Games (its game remover, with the game's product id after -p), the EA app (an EA publisher, with __Installer\installerdata.xml in the game's folder) and Battle.net (its
/// uninstaller, with the game's --uid). Each is started through its launcher, which keeps handling updates and sign-in.
/// Only reads the registry and those files; never writes.
/// </summary>
public static partial class WindowsLaunchers
{
    public static IEnumerable<InstalledGame> Scan()
    {
        if (!OperatingSystem.IsWindows()) return [];
        return FromEntries(ReadUninstall(), File.Exists, path => File.ReadAllText(path), BattleNetExe());
    }

    /// <summary>The games among these programs (files read through the given functions, for tests). Public for tests.</summary>
    public static IEnumerable<InstalledGame> FromEntries(IEnumerable<UninstallEntry> entries, Func<string, bool> exists, Func<string, string> read, string? battleNetExe)
    {
        var list = new List<InstalledGame>();
        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Name)) continue;
            string? dir = string.IsNullOrWhiteSpace(e.InstallLocation) ? null : e.InstallLocation.Trim().Trim('"').TrimEnd('\\', '/');
            string? icon = IconFile(e.Icon, exists);

            // Ubisoft Connect: "Uplay Install 635" → uplay://launch/635/0
            if (UplayKey().Match(e.Key) is { Success: true } u)
            {
                list.Add(new InstalledGame("ubisoft:" + u.Groups[1].Value, e.Name.Trim(), LocalStore.Ubisoft,
                    LocalLaunch.Link($"uplay://launch/{u.Groups[1].Value}/0"), ArtPath: icon, InstallDir: dir));
                continue;
            }

            // Amazon Games: "Amazon Game Remover.exe" -m Game -p amzn1.adg.product.… → amazon-games://play/…
            if (e.UninstallString is { } rm && rm.Contains("Amazon Game Remover", StringComparison.OrdinalIgnoreCase) && AmazonId().Match(rm) is { Success: true } a)
            {
                list.Add(new InstalledGame("amazon:" + a.Groups[1].Value, e.Name.Trim(), LocalStore.Amazon,
                    LocalLaunch.Link($"amazon-games://play/{a.Groups[1].Value}"), ArtPath: icon, InstallDir: dir));
                continue;
            }

            // Battle.net: its uninstaller names the game: --uid=prometheus
            if (e.UninstallString is { } un && un.Contains("Battle.net", StringComparison.OrdinalIgnoreCase) && UidArg().Match(un) is { Success: true } b)
            {
                string uid = b.Groups[1].Value.ToLowerInvariant();
                if (uid is "battle.net" or "bna" or "agent") continue;
                var launch = BattleNetCodes.TryGetValue(uid, out var code) && battleNetExe is not null
                    ? new LocalLaunch(File: battleNetExe, Args: [$"--exec=launch {code}"])
                    : LocalLaunch.Link(code is not null ? $"battlenet://{code}" : "battlenet://");
                list.Add(new InstalledGame("battlenet:" + uid, e.Name.Trim(), LocalStore.BattleNet, launch, ArtPath: icon, InstallDir: dir));
                continue;
            }

            // EA app: published by EA, with the installer's record of the game's content id beside it.
            if (dir is not null && e.Publisher is { } pub && pub.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase)
                && !e.Name.StartsWith("EA app", StringComparison.OrdinalIgnoreCase) && !e.Name.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                string data = Path.Combine(dir, "__Installer", "installerdata.xml");
                if (!exists(data)) continue;
                string? id;
                try { id = ContentId(read(data)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { continue; }
                if (id is null) continue;
                list.Add(new InstalledGame("ea:" + id, e.Name.Trim(), LocalStore.Ea,
                    LocalLaunch.Link($"origin2://game/launch?offerIds={Uri.EscapeDataString(id)}"), ArtPath: icon, InstallDir: dir));
            }
        }
        return list;
    }

    /// <summary>installerdata.xml's first content id (&lt;contentIDs&gt;&lt;contentID&gt;…). Public for tests.</summary>
    public static string? ContentId(string xml)
    {
        var doc = XDocument.Parse(xml);
        return doc.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals("contentID", StringComparison.OrdinalIgnoreCase) && x.Value.Trim().Length > 0)?.Value.Trim();
    }

    /// <summary>Battle.net's uids (in its uninstaller) and the product codes its --exec="launch" takes.</summary>
    private static readonly Dictionary<string, string> BattleNetCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["prometheus"] = "Pro",   // Overwatch 2
        ["wow"] = "WoW",          // World of Warcraft
        ["diablo3"] = "D3",
        ["fenris"] = "Fen",       // Diablo IV
        ["osi"] = "OSI",          // Diablo II: Resurrected
        ["s2"] = "S2",            // StarCraft II
        ["s1"] = "S1",            // StarCraft Remastered
        ["heroes"] = "Hero",      // Heroes of the Storm
        ["hs_beta"] = "WTCG",     // Hearthstone
        ["w3"] = "W3",            // Warcraft III: Reforged
        ["viper"] = "VIPR",       // Call of Duty: Black Ops 4
        ["odin"] = "ODIN",        // Call of Duty: Modern Warfare (2019)
        ["lazarus"] = "LAZR",     // Call of Duty: Modern Warfare II
        ["zeus"] = "ZEUS",        // Call of Duty: Black Ops Cold War
        ["fore"] = "FORE",        // Call of Duty: Vanguard
    };

    /// <summary>The program's picture when it's an image file Home can show (not an icon inside an .exe).</summary>
    private static string? IconFile(string? icon, Func<string, bool> exists)
    {
        if (string.IsNullOrWhiteSpace(icon)) return null;
        string path = icon.Trim().Trim('"');
        if (path.LastIndexOf(',') is var comma and > 1) path = path[..comma].Trim('"');
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" && exists(path) ? path : null;
    }

    private static string? BattleNetExe()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            if (root.Length == 0) continue;
            string exe = Path.Combine(root, "Battle.net", "Battle.net.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<UninstallEntry> ReadUninstall()
    {
        var list = new List<UninstallEntry>();
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var (hive, view) in new[]
                 {
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
                     (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32),
                     (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
                 })
        {
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(path);
                if (key is null) continue;
                foreach (var name in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(name);
                    if (sub is null) continue;
                    string? S(string v) => sub.GetValue(v) as string;
                    list.Add(new UninstallEntry(name, S("DisplayName"), S("Publisher"), S("InstallLocation"), S("UninstallString"), S("DisplayIcon")));
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return list.DistinctBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList();
    }

    [GeneratedRegex(@"^Uplay Install (\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex UplayKey();

    [GeneratedRegex(@"\s-p\s+""?([A-Za-z0-9_.\-]+)")]
    private static partial Regex AmazonId();

    [GeneratedRegex(@"--uid=""?([A-Za-z0-9_.\-]+)")]
    private static partial Regex UidArg();
}
