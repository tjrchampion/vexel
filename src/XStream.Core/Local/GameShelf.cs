using System.Text.Json;

namespace XStream.Core.Local;

/// <summary>A collection of your own: its name and its games (by <see cref="GameShelf.Key"/>).</summary>
public sealed class ShelfCollection
{
    public string Name { get; set; } = "";
    public List<string> Games { get; set; } = [];
}

/// <summary>
/// What you've made of your library (~/.xstream/shelf.json): favourites, collections, the picture you chose for a game, and
/// when Vexel first saw each. Kept by the game's name, so a game on your Xbox and your PC is the same one in both.
/// </summary>
public sealed class GameShelf
{
    private readonly string _file;
    private readonly Saved _saved;
    public const int MaxName = 30;

    public GameShelf(string? file = null)
    {
        _file = file ?? Path.Combine(Config.AppPaths.Root, "shelf.json");
        _saved = Load(_file);
    }

    /// <summary>Something changed.</summary>
    public event Action? Changed;

    /// <summary>What a game is kept by: its name, tidied; or, for one whose name tidies away to nothing, its own key.</summary>
    public static string Key(string title, string fallback) => Xbox.GameLibrary.NameKey(title) is { Length: > 0 } k ? k : fallback;

    public bool IsFavourite(string key) => _saved.Favourites.Contains(key);
    public IReadOnlyCollection<string> Favourites => _saved.Favourites;
    public bool ToggleFavourite(string key)
    {
        bool on = _saved.Favourites.Add(key);
        if (!on) _saved.Favourites.Remove(key);
        Save();
        return on;
    }

    public IReadOnlyList<ShelfCollection> Collections => _saved.Collections;
    public ShelfCollection? Collection(string name) => _saved.Collections.FirstOrDefault(c => string.Equals(c.Name, name.Trim(), StringComparison.CurrentCultureIgnoreCase));

    /// <summary>A new collection, or the one already called that. Null: no name.</summary>
    public ShelfCollection? Create(string name)
    {
        name = Tidy(name);
        if (name.Length == 0) return null;
        if (Collection(name) is { } there) return there;
        var c = new ShelfCollection { Name = name };
        _saved.Collections.Add(c);
        Save();
        return c;
    }

    /// <summary>False when there's no name, or another collection has it.</summary>
    public bool Rename(ShelfCollection c, string name)
    {
        name = Tidy(name);
        if (name.Length == 0 || (Collection(name) is { } other && other != c)) return false;
        c.Name = name;
        Save();
        return true;
    }

    public void Delete(ShelfCollection c) { if (_saved.Collections.Remove(c)) Save(); }

    /// <summary>In it or out of it; true when it's now in.</summary>
    public bool Toggle(ShelfCollection c, string key)
    {
        bool on = !c.Games.Contains(key);
        if (on) c.Games.Add(key); else c.Games.Remove(key);
        Save();
        return on;
    }

    private static string Tidy(string name)
    {
        name = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return name.Length > MaxName ? name[..MaxName].Trim() : name;
    }

    /// <summary>The picture you chose (null: the store's own, or the file's gone).</summary>
    public string? Art(string key) => _saved.Art.TryGetValue(key, out var p) && File.Exists(p) ? p : null;

    /// <summary>Keeps a copy of a picture for a game. Null when it worked, else why not.</summary>
    public string? SetArt(string key, byte[] image)
    {
        if (ImageKind(image) is not { } ext) return "That isn't a picture Vexel can show (JPEG, PNG or WebP).";
        try
        {
            string dir = Path.Combine(Path.GetDirectoryName(_file)!, "chosen-art");
            Directory.CreateDirectory(dir);
            // A new name each time, so tiles notice it changed.
            string path = Path.Combine(dir, $"{MacApps.Hash(key)}-{DateTime.UtcNow.Ticks:x}{ext}");
            File.WriteAllBytes(path, image);
            ClearFile(key);
            _saved.Art[key] = path;
            Save();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "Couldn't keep the picture: " + e.Message; }
    }

    public void ClearArt(string key)
    {
        ClearFile(key);
        if (_saved.Art.Remove(key)) Save();
    }

    private void ClearFile(string key)
    {
        if (_saved.Art.TryGetValue(key, out var old)) try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>".jpg", ".png" or ".webp" by what's in the file, not its name. Public for tests.</summary>
    public static string? ImageKind(ReadOnlySpan<byte> b) =>
        b.Length < 12 ? null
        : b[0] == 0xFF && b[1] == 0xD8 ? ".jpg"
        : b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G' ? ".png"
        : b[0] == 'R' && b[1] == 'I' && b[8] == 'W' && b[9] == 'E' ? ".webp" : null;

    /// <summary>When Vexel first saw a game (null: there from the start, or never).</summary>
    public DateTimeOffset? FirstSeen(string key) => _saved.Seen.TryGetValue(key, out long t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;

    /// <summary>Notes the games there are now. The first time, they're all "there from the start", in one go.</summary>
    public void Saw(IEnumerable<string> keys, DateTimeOffset now)
    {
        bool first = _saved.Seen.Count == 0, any = false;
        foreach (var k in keys)
            if (_saved.Seen.TryAdd(k, first ? 0 : now.ToUnixTimeSeconds())) any = true;
        if (any) Write();
    }

    /// <summary>In this order ("name", "recent", "played", "new"). Games the order says nothing about come after, A to Z.</summary>
    public static IEnumerable<T> Sorted<T>(IEnumerable<T> games, string sort, Func<T, string> title, Func<T, DateTimeOffset?> when, Func<T, TimeSpan> played, Func<T, DateTimeOffset?> seen)
    {
        var az = games.OrderBy(title, StringComparer.CurrentCultureIgnoreCase);
        return sort switch
        {
            "recent" => az.OrderByDescending(g => when(g) ?? DateTimeOffset.MinValue),
            "played" => az.OrderByDescending(played),
            "new" => az.OrderByDescending(g => seen(g) ?? DateTimeOffset.MinValue),
            _ => az,
        };
    }

    private void Save() { Write(); Changed?.Invoke(); }

    private void Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_saved));
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    private static Saved Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(file)) is { } s)
                return new Saved { Favourites = s.Favourites ?? [], Collections = (s.Collections ?? []).Where(c => c is { Name.Length: > 0 }).ToList(), Art = s.Art ?? [], Seen = s.Seen ?? [] };
            }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            try { File.Copy(file, file + ".bad", overwrite: true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { } // never lost to one bad read
        }
        return new Saved();
    }

    private sealed class Saved
    {
        public HashSet<string> Favourites { get; set; } = [];
        public List<ShelfCollection> Collections { get; set; } = [];
        public Dictionary<string, string> Art { get; set; } = [];
        public Dictionary<string, long> Seen { get; set; } = [];
    }
}
