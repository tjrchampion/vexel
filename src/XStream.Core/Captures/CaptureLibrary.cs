using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace XStream.Core.Captures;

public enum CaptureKind { Screenshot, Clip, Achievement }

/// <summary>Which captures the Clips page shows.</summary>
public enum CaptureFilter { All, Screenshots, Clips, Achievements }

/// <summary>
/// What Vexel knows about a capture, kept in a small JSON file beside it (see <see cref="CaptureFiles"/>): the game,
/// the console, and for achievement clips the achievement. Everything is optional: older captures have no sidecar.
/// </summary>
public sealed record CaptureInfo
{
    public CaptureKind Kind { get; init; }
    public string? Game { get; init; }
    public string? TitleId { get; init; }
    public string? Console { get; init; }
    public string? Achievement { get; init; }
    public int? Gamerscore { get; init; }
    /// <summary>A clip's length in seconds.</summary>
    public double? Seconds { get; init; }
    public DateTime? At { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
}

/// <summary>One screenshot or clip on disk.</summary>
public sealed record Capture(string Path, CaptureInfo Info, DateTime At, long Bytes)
{
    public CaptureKind Kind => Info.Kind;
    public bool IsVideo => Kind is not CaptureKind.Screenshot;
    /// <summary>The game it's filed under on the Clips page ("Other" when not known).</summary>
    public string GameLabel => Info.Game is { Length: > 0 } g ? g : CaptureLibrary.OtherGame;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
}

/// <summary>
/// Where a capture's sidecar and thumbnail live: a hidden ".vexel" folder next to it, named after the capture
/// ("Vexel Xbox 2026-11-28 20.15.03.mp4" has ".vexel/Vexel Xbox 2026-11-28 20.15.03.mp4.json" and ".jpg").
/// Kept out of the way so Pictures › Vexel shows only the pictures.
/// </summary>
public static class CaptureFiles
{
    public const string FolderName = ".vexel";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string SidecarPath(string capture) => Path.Combine(MetaFolder(capture), Path.GetFileName(capture) + ".json");
    public static string ThumbnailPath(string capture) => Path.Combine(MetaFolder(capture), Path.GetFileName(capture) + ".jpg");

    private static string MetaFolder(string capture) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(capture))!, FolderName);

    /// <summary>Make the ".vexel" folder (hidden on Windows, where a leading dot doesn't hide it).</summary>
    public static void EnsureFolder(string capture)
    {
        var dir = Directory.CreateDirectory(MetaFolder(capture));
        if (OperatingSystem.IsWindows() && !dir.Attributes.HasFlag(FileAttributes.Hidden))
            try { dir.Attributes |= FileAttributes.Hidden; } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public static void Write(string capture, CaptureInfo info)
    {
        EnsureFolder(capture);
        File.WriteAllText(SidecarPath(capture), JsonSerializer.Serialize(info, Json));
    }

    /// <summary>The sidecar, or null if there's none or it can't be read.</summary>
    public static CaptureInfo? Read(string capture)
    {
        try { return File.Exists(SidecarPath(capture)) ? JsonSerializer.Deserialize<CaptureInfo>(File.ReadAllText(SidecarPath(capture)), Json) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>Finds, sorts, groups, renames and deletes captures (the Clips page's model; no UI here).</summary>
public static class CaptureLibrary
{
    public const string OtherGame = "Other";

    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg"];
    private static readonly string[] Videos = [".mp4"];

    // "Vexel <console> 2026-11-28 20.15.03" and "Vexel Achievement - <name> 2026-11-28 20.15.03".
    private static readonly Regex Named = new(@"^Vexel (?:(?<ach>Achievement)(?: - (?<name>.+?))?|(?<console>.+?))?\s*(?<at>\d{4}-\d{2}-\d{2} \d{2}\.\d{2}\.\d{2})",
        RegexOptions.CultureInvariant);

    public static bool IsCaptureFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return Pictures.Contains(ext) || Videos.Contains(ext);
    }

    /// <summary>Every capture in these folders (top level only), newest first.</summary>
    public static List<Capture> Scan(IEnumerable<string> folders)
    {
        var list = new List<Capture>();
        foreach (var folder in folders.Distinct())
        {
            if (!Directory.Exists(folder)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files)
                if (IsCaptureFile(f) && Load(f) is { } c) list.Add(c);
        }
        return list.OrderByDescending(c => c.At).ToList();
    }

    /// <summary>One capture: its sidecar when there is one, else what its name and type say.</summary>
    public static Capture? Load(string path)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists) return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var guess = FromName(path);
        var info = CaptureFiles.Read(path) is { } side ? side with { Console = side.Console ?? guess.Console } : guess;
        return new Capture(path, info, info.At ?? guess.At ?? fi.LastWriteTime, fi.Length);
    }

    /// <summary>What a capture's file name says (Vexel's own naming), for captures without a sidecar.</summary>
    public static CaptureInfo FromName(string path)
    {
        bool video = Videos.Contains(Path.GetExtension(path).ToLowerInvariant());
        var m = Named.Match(Path.GetFileNameWithoutExtension(path));
        if (!m.Success) return new CaptureInfo { Kind = video ? CaptureKind.Clip : CaptureKind.Screenshot };
        DateTime? at = DateTime.TryParseExact(m.Groups["at"].Value, "yyyy-MM-dd HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? t : null;
        bool ach = m.Groups["ach"].Success && video;
        return new CaptureInfo
        {
            Kind = ach ? CaptureKind.Achievement : video ? CaptureKind.Clip : CaptureKind.Screenshot,
            Achievement = ach && m.Groups["name"].Success ? m.Groups["name"].Value : null,
            Console = !ach && m.Groups["console"].Success ? m.Groups["console"].Value.Trim() : null,
            At = at,
        };
    }

    public static bool Matches(Capture c, CaptureFilter filter, string? game = null) =>
        (filter switch
        {
            CaptureFilter.Screenshots => c.Kind == CaptureKind.Screenshot,
            CaptureFilter.Clips => c.IsVideo,
            CaptureFilter.Achievements => c.Kind == CaptureKind.Achievement,
            _ => true,
        }) && (game is null || c.GameLabel == game);

    /// <summary>
    /// Captures by game: the game with the newest capture first, each game's captures newest first, and "Other"
    /// (captures with no game) always last.
    /// </summary>
    public static List<(string Game, List<Capture> Items)> Group(IEnumerable<Capture> captures, CaptureFilter filter = CaptureFilter.All, string? game = null) =>
        captures.Where(c => Matches(c, filter, game))
            .GroupBy(c => c.GameLabel)
            .Select(g => (g.Key, g.OrderByDescending(c => c.At).ToList()))
            .OrderBy(g => g.Key == OtherGame ? 1 : 0)
            .ThenByDescending(g => g.Item2[0].At)
            .ToList();

    /// <summary>The games there are captures of, in the same order as <see cref="Group"/>.</summary>
    public static List<string> Games(IEnumerable<Capture> captures) => Group(captures).Select(g => g.Game).ToList();

    /// <summary>A file name the user typed is usable: not empty, no folder separators or characters the OS refuses.</summary>
    public static string? CleanName(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        string clean = new string(name.Where(ch => !bad.Contains(ch) && !char.IsControl(ch)).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? null : clean.Length > 120 ? clean[..120].Trim() : clean;
    }

    /// <summary>Renames a capture (same folder and extension), its sidecar and thumbnail with it. Returns the new path.</summary>
    public static string Rename(string path, string newName)
    {
        string clean = CleanName(newName) ?? throw new ArgumentException("Type a name.");
        string to = Path.Combine(Path.GetDirectoryName(path)!, clean + Path.GetExtension(path));
        if (string.Equals(to, path, StringComparison.Ordinal)) return path;
        bool caseOnly = string.Equals(to, path, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && File.Exists(to)) throw new IOException("There's already a file with that name.");
        File.Move(path, to);
        MoveMeta(CaptureFiles.SidecarPath(path), CaptureFiles.SidecarPath(to));
        MoveMeta(CaptureFiles.ThumbnailPath(path), CaptureFiles.ThumbnailPath(to));
        return to;
    }

    /// <summary>Deletes a capture with its sidecar and thumbnail.</summary>
    public static void Delete(string path)
    {
        File.Delete(path);
        foreach (var meta in new[] { CaptureFiles.SidecarPath(path), CaptureFiles.ThumbnailPath(path) })
            try { if (File.Exists(meta)) File.Delete(meta); } catch (IOException) { }
    }

    /// <summary>Where a trimmed copy goes: "<name> trimmed.mp4", or "<name> trimmed 2.mp4" and so on if taken.</summary>
    public static string TrimmedPath(string path)
    {
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        stem = Regex.Replace(stem, @" trimmed(?: \d+)?$", "");
        for (int n = 1; ; n++)
        {
            string candidate = Path.Combine(dir, $"{stem} trimmed{(n > 1 ? " " + n : "")}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static void MoveMeta(string from, string to)
    {
        try { if (File.Exists(from)) File.Move(from, to, overwrite: true); } catch (IOException) { }
    }
}
