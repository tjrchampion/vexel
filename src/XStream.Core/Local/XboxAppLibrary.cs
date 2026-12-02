using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace XStream.Core.Local;

/// <summary>
/// Games installed through the Xbox app (Game Pass and Microsoft Store PC games), on Windows. The Xbox app puts each
/// game in a folder of its own under an "XboxGames" folder on any drive (the drive's ".GamingRoot" file names the
/// folder when you've picked another), with a MicrosoftGame.config describing it. A game is started the way the Xbox
/// app and the Start menu start it: as the installed app (shell:AppsFolder\PackageFamilyName!AppId), so its updates,
/// licence and cloud saves stay the Xbox app's. Only reads those files; never writes.
/// </summary>
public static class XboxAppLibrary
{
    /// <summary>The Xbox app's game folders on this computer's drives (Windows only).</summary>
    public static IReadOnlyList<string> Roots()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                string root = drive.RootDirectory.FullName;
                string marker = Path.Combine(root, ".GamingRoot");
                if (File.Exists(marker))
                    foreach (var dir in GamingRoot(File.ReadAllBytes(marker)))
                        roots.Add(Path.IsPathRooted(dir) ? dir : Path.Combine(root, dir));
                roots.Add(Path.Combine(root, "XboxGames"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// A drive's ".GamingRoot": "RGBX", a count, then the game folders as UTF-16 strings, each ended by a zero (relative
    /// to the drive). Public for tests.
    /// </summary>
    public static IReadOnlyList<string> GamingRoot(byte[] data)
    {
        if (data.Length < 10 || data[0] != 'R' || data[1] != 'G' || data[2] != 'B' || data[3] != 'X') return [];
        return Encoding.Unicode.GetString(data, 8, (data.Length - 8) & ~1)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0 && s.IndexOfAny(Path.GetInvalidPathChars()) < 0).ToList();
    }

    public static IEnumerable<InstalledGame> Scan(IReadOnlyList<string> roots)
    {
        var list = new List<InstalledGame>();
        foreach (var root in roots)
        {
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root).ToList(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dir in dirs)
            {
                // Usually <game>\Content\MicrosoftGame.config; some games keep it at the top.
                foreach (var content in new[] { Path.Combine(dir, "Content"), dir })
                {
                    string file = Path.Combine(content, "MicrosoftGame.config");
                    if (!File.Exists(file)) continue;
                    try
                    {
                        if (Parse(File.ReadAllText(file), content, Path.GetFileName(dir)) is { } g) list.Add(g);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
                    break;
                }
            }
        }
        return list;
    }

    /// <summary>One MicrosoftGame.config (its folder, and the game's folder name for when it has no plain name). Public for tests.</summary>
    public static InstalledGame? Parse(string xml, string contentDir, string folderName)
    {
        var doc = XDocument.Parse(xml);
        XElement? El(string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name);
        string? Attr(XElement? e, string name) => e?.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

        var identity = El("Identity");
        string? name = Attr(identity, "Name"), publisher = Attr(identity, "Publisher");
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(publisher)) return null;
        var exe = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Executable" && Attr(e, "Id") is { Length: > 0 });
        string appId = Attr(exe, "Id") ?? "Game";

        var visuals = El("ShellVisuals");
        string? display = Attr(visuals, "DefaultDisplayName");
        // "ms-resource:…" names live in the package's resources: the folder's name (the Xbox app names it after the game) instead.
        string title = string.IsNullOrWhiteSpace(display) || display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? folderName : display.Trim();

        string? Image(string attr) => Attr(visuals, attr) is { Length: > 0 } rel && File.Exists(Path.Combine(contentDir, rel)) ? Path.Combine(contentDir, rel) : null;
        string family = $"{name}_{PublisherId(publisher)}";
        return new InstalledGame("xboxapp:" + name, title, LocalStore.Xbox,
            new LocalLaunch(File: "explorer.exe", Args: [$@"shell:AppsFolder\{family}!{appId}"]),
            ArtPath: Image("Square480x480Logo") ?? Image("Square150x150Logo") ?? Image("StoreLogo"),
            HeroPath: Image("SplashScreenImage"),
            InstallDir: contentDir);
    }

    /// <summary>
    /// Windows' publisher id, the part after the "_" in a package family name: the first 8 bytes of SHA-256 of the
    /// publisher (UTF-16), as 13 base-32 characters. Public for tests ("CN=Microsoft Corporation, …" → 8wekyb3d8bbwe).
    /// </summary>
    public static string PublisherId(string publisher)
    {
        const string alphabet = "0123456789abcdefghjkmnpqrstvwxyz";
        var hash = SHA256.HashData(Encoding.Unicode.GetBytes(publisher));
        ulong bits = 0;
        for (int i = 0; i < 8; i++) bits = (bits << 8) | hash[i];
        var sb = new StringBuilder(13);
        // 64 bits, padded with a zero to 65: thirteen groups of five.
        for (int i = 0; i < 13; i++)
        {
            int shift = 59 - i * 5;
            int v = shift >= 0 ? (int)((bits >> shift) & 31) : (int)((bits << 1) & 31);
            sb.Append(alphabet[v]);
        }
        return sb.ToString();
    }
}
