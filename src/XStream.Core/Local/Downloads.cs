using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XStream.Core.Handheld;

namespace XStream.Core.Local;

public enum DownloadState { Queued, Downloading, Installing, Paused }

/// <summary>A game a store on this computer is downloading, installing or updating.</summary>
/// <param name="Id">As <see cref="InstalledGame.Id"/>, where the store's installed games are known the same way.</param>
/// <param name="Done">Bytes so far, when the store says (null: it only says that it's under way).</param>
/// <param name="Percent">0 to 1, when known.</param>
/// <param name="About">How far is worked out, not said.</param>
/// <param name="Speed">Bytes a second, when the store says.</param>
public sealed record GameDownload(string Id, string Title, LocalStore Store, DownloadState State, bool Update,
    double? Percent = null, long? Done = null, long? Total = null, double? Speed = null, TimeSpan? Left = null, bool About = false)
{
    /// <summary>Opens the store's own downloads, where it's paused or cancelled.</summary>
    public LocalLaunch Open => LocalLaunch.Link(Store switch
    {
        LocalStore.Steam => "steam://open/downloads",
        LocalStore.Epic => "com.epicgames.launcher://store/library",
        LocalStore.Heroic => "heroic://ping", // anything but a launch brings its window up
        LocalStore.Xbox => "ms-windows-store://downloadsandupdates",
        _ => "battlenet://",
    });
}

/// <summary>
/// What the stores' own programs are downloading, from what they keep on this computer. Only reads, and asks no server.
/// Steam, Battle.net and Heroic say how far they've got; so does Windows for the Xbox app and Microsoft Store, if it lets
/// Vexel ask; Epic only says an install isn't finished. GOG Galaxy, Amazon Games, the EA app and Ubisoft Connect keep
/// nothing dependable to read.
/// </summary>
public static partial class Downloads
{
    public static IReadOnlyList<GameDownload> Scan(LocalPaths paths, IReadOnlyList<InstalledGame> installed, Action<string>? log = null)
    {
        var all = new List<GameDownload>();
        List<string>? running = null;
        bool Runs(params string[] names)
        {
            running ??= RunningGames.Processes().Select(p => FileName(p.Path)).ToList();
            return names.Any(n => running.Contains(n, StringComparer.OrdinalIgnoreCase));
        }
        void Add(string what, Func<IEnumerable<GameDownload>> scan)
        {
            try { all.AddRange(scan()); }
            catch (Exception e) { log?.Invoke($"Downloads: couldn't read {what}: {e.Message}"); }
        }
        foreach (var root in paths.SteamRoots) Add("Steam", () => Steam(root, () => Runs("steam", "steam.exe", "steam_osx"), DateTime.Now));
        foreach (var dir in paths.EpicManifestDirs) Add("Epic", () => Epic(dir, () => Runs("EpicGamesLauncher.exe", "EpicGamesLauncher", "EpicGamesLauncher-Mac-Shipping")));
        if (BattleNetDb is { } bn) Add("Battle.net", () => BattleNet(File.ReadAllBytes(bn), () => Runs("Agent.exe", "Agent", "Battle.net.exe", "Battle.net")));
        foreach (var dir in paths.HeroicDirs) Add("Heroic", () => Heroic(Text(Path.Combine(dir, "store", "download-manager.json")), HeroicLog(dir), DateTime.Now));
        if (OperatingSystem.IsWindows()) all.AddRange(StoreQueue(installed, log));
        return all.DistinctBy(d => d.Id).OrderBy(d => d.State is DownloadState.Downloading or DownloadState.Installing ? 0 : d.State == DownloadState.Queued ? 1 : 2)
            .ThenBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static Task<IReadOnlyList<GameDownload>>? _queue;
    private static IReadOnlyList<GameDownload> _queueLast = [];
    /// <summary>Windows' queue, waited for only briefly: if its service is slow, the other stores aren't held up.</summary>
    private static IReadOnlyList<GameDownload> StoreQueue(IReadOnlyList<InstalledGame> installed, Action<string>? log)
    {
        _queue ??= Task.Run(() => WindowsStoreQueue.Read(installed));
        try
        {
            if (!_queue.Wait(1500)) return _queueLast;
            _queueLast = _queue.Result;
        }
        catch (AggregateException e) { log?.Invoke("Downloads: couldn't read the Microsoft Store: " + e.InnerException?.Message); _queueLast = []; }
        _queue = null;
        return _queueLast;
    }

    /// <summary>The program's own name, from its path or command line.</summary>
    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..].Split(" -")[0];

    private static string? Text(string file, int last = 4 << 20)
    {
        try
        {
            if (!File.Exists(file)) return null;
            using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length > last) f.Seek(-last, SeekOrigin.End);
            using var r = new StreamReader(f);
            return r.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // ---- Steam: what each game's manifest says of its bytes, and its content log of what it's doing now ----

    private const long Installed = 4, Uninstalling = 2048, Running = 256, Paused = 512, Started = 1024;

    public static IEnumerable<GameDownload> Steam(string root, Func<bool> running, DateTime now)
    {
        SteamLog? log = null;
        foreach (var lib in SteamLibrary.LibraryFolders(root))
        {
            string dir = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(dir)) continue;
            foreach (var m in Directory.GetFiles(dir, "appmanifest_*.acf"))
            {
                var app = TextVdf.Load(m)?.Child("AppState");
                if (app?["appid"] is not { Length: > 0 } id || app["name"] is not { Length: > 0 } name || SteamLibrary.IsTool(id, name)) continue;
                long flags = app.Long("StateFlags") ?? 0;
                bool update = (flags & Installed) != 0;
                if ((flags & Uninstalling) != 0) continue;
                // An update Steam has only scheduled isn't a download yet; a new game's is, from the moment it's asked for.
                log ??= SteamLog.Parse(Text(Path.Combine(root, "logs", "content_log.txt"), 512 << 10) ?? "");
                var said = log.For(id);
                if (update && (said is { Over: true } || said is null && (flags & (Running | Started | Paused)) == 0)) continue;
                long total = app.Long("BytesToDownload") ?? 0, done = app.Long("BytesDownloaded") ?? 0, stage = app.Long("BytesToStage") ?? 0, staged = app.Long("BytesStaged") ?? 0;
                if (said is { Download: > 0 } s && total == 0) total = s.Download;
                // Steam writes a manifest only now and then, so a download under way is followed by the speeds in its log.
                bool about = false;
                if (said is { Over: false, State: DownloadState.Downloading } && total > 0 && log.Estimate(id, now) is { } est && est > done)
                    (done, about) = (Math.Min(est, (long)(total * 0.97)), true);
                done = total > 0 ? Math.Min(done, total) : done;
                var state = !running() ? DownloadState.Paused
                    : said is { Over: false } x ? x.State
                    : (flags & Paused) != 0 ? DownloadState.Paused : (flags & (Running | Started)) != 0 ? DownloadState.Downloading : DownloadState.Queued;
                if (state == DownloadState.Downloading && total > 0 && done >= total) state = DownloadState.Installing;
                double? percent = state == DownloadState.Installing && done >= total && stage > 0 ? Math.Clamp((double)staged / stage, 0, 1)
                    : total > 0 ? (double)done / total : null;
                double? speed = state == DownloadState.Downloading && log.Speed is { } sp && now - log.SpeedAt is { TotalMinutes: >= 0 and < 2 } ? sp : null;
                yield return new("steam:" + id, name, LocalStore.Steam, state, update, percent, total > 0 ? done : null, total > 0 ? total : null, speed, About: about && state == DownloadState.Downloading);
            }
        }
    }

    /// <summary>Steam's logs/content_log.txt: each game's last state, and the last download speed. Public for tests.</summary>
    public sealed partial class SteamLog
    {
        /// <param name="Over">Nothing under way: installed, uninstalled, or only due an update.</param>
        public sealed record Said(DownloadState State, bool Over, long Download);
        private readonly Dictionary<string, (string State, string Doing, long Download)> _apps = [];
        private readonly Dictionary<string, (DateTime At, long Had)> _started = [];
        private readonly List<(DateTime At, double Speed)> _speeds = [];

        /// <summary>Bytes so far, from when it began and each speed Steam wrote down since (about one a minute). Null: no telling.</summary>
        public long? Estimate(string id, DateTime now)
        {
            if (!_started.TryGetValue(id, out var s) || now < s.At || now - s.At > TimeSpan.FromDays(2)) return null;
            var since = _speeds.Where(x => x.At > s.At && x.At <= now).ToList();
            // Nothing written yet: the last speed seen, if that was today's.
            if (since.Count == 0)
                return _speeds.LastOrDefault(x => x.At <= s.At && x.Speed > 0) is { Speed: > 0 } before && s.At - before.At < TimeSpan.FromHours(12)
                    ? s.Had + (long)(before.Speed * Math.Min((now - s.At).TotalSeconds, 90)) : null;
            double bytes = s.Had;
            var last = s.At;
            foreach (var (at, speed) in since) { bytes += speed * Math.Min((at - last).TotalSeconds, 180); last = at; }
            bytes += since[^1].Speed * Math.Min((now - last).TotalSeconds, 90); // up to now, at the last speed
            return (long)bytes;
        }
        public double? Speed { get; private set; }
        public DateTime SpeedAt { get; private set; }

        public static SteamLog Parse(string text)
        {
            var log = new SteamLog();
            foreach (var line in text.Split('\n'))
            {
                if (App().Match(line) is { Success: true } m)
                {
                    string id = m.Groups[1].Value, what = m.Groups[2].Value, rest = m.Groups[3].Value;
                    var a = log._apps.GetValueOrDefault(id, ("", "", 0L));
                    if (what == "state changed") a.Item1 = rest;
                    else if (what == "App update changed") a.Item2 = rest;
                    else if (Bytes().Match(rest) is { Success: true } b)
                    {
                        a.Item3 = long.Parse(b.Groups[2].Value, CultureInfo.InvariantCulture);
                        if (Stamp().Match(line) is { Success: true } st && DateTime.TryParse(st.Groups[1].Value, CultureInfo.InvariantCulture, out var began))
                            log._started[id] = (began, long.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture));
                    }
                    else continue;
                    log._apps[id] = a;
                }
                else if (Rate().Match(line) is { Success: true } r && DateTime.TryParse(r.Groups[1].Value, CultureInfo.InvariantCulture, out var at)
                         && double.TryParse(r.Groups[2].Value, CultureInfo.InvariantCulture, out var mbps))
                {
                    (log.Speed, log.SpeedAt) = (mbps > 0 ? mbps * 1e6 / 8 : null, at);
                    log._speeds.Add((at, mbps * 1e6 / 8));
                }
            }
            return log;
        }

        public Said? For(string id)
        {
            if (!_apps.TryGetValue(id, out var a) || a.State.Length == 0) return null;
            bool Is(string s) => a.State.Split(',').Any(x => x.Trim().StartsWith(s, StringComparison.Ordinal));
            if (Is("Update Running"))
                return new(a.Doing.Contains("Downloading", StringComparison.Ordinal) || a.Doing.Length == 0 || a.Doing.StartsWith("None", StringComparison.Ordinal) ? DownloadState.Downloading : DownloadState.Installing, false, a.Download);
            if (Is("Update Paused")) return new(DownloadState.Paused, false, a.Download);
            if (Is("Update Queued")) return new(DownloadState.Queued, false, a.Download);
            if (Is("Update Started")) return new(DownloadState.Paused, false, a.Download); // begun, and not going now
            return new(DownloadState.Queued, true, a.Download);
        }

        [GeneratedRegex(@"^\[([\d\- :]+)\]")] private static partial Regex Stamp();
        [GeneratedRegex(@"AppID (\d+) (state changed|App update changed|update started) : (.*)")] private static partial Regex App();
        [GeneratedRegex(@"^download (\d+)/(\d+)")] private static partial Regex Bytes();
        [GeneratedRegex(@"^\[([\d\- :]+)\] Current download rate: ([\d.]+) Mbps")] private static partial Regex Rate();
    }

    // ---- Epic: an install that isn't finished (it doesn't say how far) ----

    public static IEnumerable<GameDownload> Epic(string manifests, Func<bool> running)
    {
        var seen = new HashSet<string>();
        foreach (var (dir, pending) in new[] { (Path.Combine(manifests, "Pending"), true), (manifests, false) })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.item"))
            {
                GameDownload? d = null;
                try { if (Text(file) is { } json) d = ParseEpic(json, pending, running); }
                catch (Exception e) when (e is JsonException or InvalidOperationException) { }
                if (d is not null && seen.Add(d.Id))
                    yield return d with { Update = pending && Directory.GetFiles(manifests, "*.item").Any(f => Complete(f, d.Id)) };
            }
        }
        static bool Complete(string file, string id)
        {
            try { return Text(file) is { } j && EpicLibrary.Parse(j)?.Id == id; }
            catch (JsonException) { return false; }
        }
    }

    /// <summary>One manifest: a game not yet whole. Public for tests.</summary>
    public static GameDownload? ParseEpic(string json, bool pending, Func<bool> running)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (OwnedGames.Text(r, "AppName") is not { Length: > 0 } app || OwnedGames.Text(r, "DisplayName") is not { Length: > 0 } name) return null;
        if (!pending && !(r.TryGetProperty("bIsIncompleteInstall", out var v) && v.ValueKind == JsonValueKind.True)) return null;
        if (OwnedGames.Text(r, "MainGameAppName") is { Length: > 0 } main && main != app) return null;
        if (r.TryGetProperty("AppCategories", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0
            && !c.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && string.Equals(x.GetString(), "games", StringComparison.OrdinalIgnoreCase))) return null;
        return new("epic:" + app, name, LocalStore.Epic, running() ? DownloadState.Installing : DownloadState.Paused, false);
    }

    // ---- Battle.net: its Agent's product.db (protocol buffers; the layout the game-scanner project documents) ----

    private static string? BattleNetDb
    {
        get
        {
            string dir = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Battle.net", "Agent") : "/Users/Shared/Battle.net/Agent";
            return OperatingSystem.IsLinux() ? null : new[] { "product.db", ".product.db" }.Select(n => Path.Combine(dir, n)).FirstOrDefault(File.Exists);
        }
    }

    /// <summary>Public for tests.</summary>
    public static IReadOnlyList<GameDownload> BattleNet(byte[] db, Func<bool> running)
    {
        var list = new List<GameDownload>();
        foreach (var p in Fields(db).Where(f => f.No == 1 && f.Data is not null).Select(f => Fields(f.Data!)))
        {
            string uid = String(p, 1);
            if (uid.Length == 0 || uid is "agent" or "battle.net" or "bna") continue;
            var cached = Sub(p, 4);
            if (cached is null) continue;
            var state = Sub(cached, 1) ?? [];
            bool installed = Number(state, 1) != 0, whole = Number(state, 3) != 0;
            var progress = Sub(cached, 4) ?? [];
            long total = Number(progress, 4), left = Number(progress, 5);
            double part = progress.Where(f => f.No == 2 && f.Bits is not null).Select(f => BitConverter.Int64BitsToDouble(f.Bits!.Value)).FirstOrDefault();
            if (whole || total <= 0 || left <= 0 || left > total) continue; // finished, or nothing begun
            string dir = String(Sub(p, 3) ?? [], 1).TrimEnd('/', '\\');
            string name = dir[(dir.LastIndexOfAny(['/', '\\']) + 1)..];
            if (name.Length == 0) continue;
            bool paused = Number(Sub(cached, 2) ?? [], 3) != 0;
            list.Add(new("battlenet:" + uid.ToLowerInvariant(), name, LocalStore.BattleNet, paused || !running() ? DownloadState.Paused : DownloadState.Downloading, installed,
                part is > 0 and <= 1 ? part : (double)(total - left) / total, total - left, total));
        }
        return list;
    }

    private readonly record struct Field(int No, long Value, long? Bits, byte[]? Data);

    private static List<Field> Fields(ReadOnlySpan<byte> b)
    {
        var list = new List<Field>();
        int i = 0;
        while (i < b.Length)
        {
            if (!Varint(b, ref i, out ulong key)) break;
            int no = (int)(key >> 3);
            switch (key & 7)
            {
                case 0: if (!Varint(b, ref i, out ulong v)) return list; list.Add(new(no, (long)v, null, null)); break;
                case 1: if (i + 8 > b.Length) return list; list.Add(new(no, 0, BitConverter.ToInt64(b.Slice(i, 8)), null)); i += 8; break;
                case 2:
                    if (!Varint(b, ref i, out ulong n) || n > (ulong)(b.Length - i)) return list;
                    list.Add(new(no, 0, null, b.Slice(i, (int)n).ToArray())); i += (int)n; break;
                case 5: i += 4; break;
                default: return list;
            }
        }
        return list;
    }

    private static bool Varint(ReadOnlySpan<byte> b, ref int i, out ulong v)
    {
        v = 0;
        for (int s = 0; i < b.Length && s < 64; s += 7) { byte c = b[i++]; v |= (ulong)(c & 127) << s; if (c < 128) return true; }
        return false;
    }

    private static List<Field>? Sub(List<Field> f, int no) => f.FirstOrDefault(x => x.No == no && x.Data is not null).Data is { } d ? Fields(d) : null;
    private static string String(List<Field> f, int no) => f.FirstOrDefault(x => x.No == no && x.Data is not null).Data is { } d ? Encoding.UTF8.GetString(d) : "";
    private static long Number(List<Field> f, int no) => f.FirstOrDefault(x => x.No == no && x.Data is null && x.Bits is null).Value;

    // ---- Heroic: its queue, and how far it's got from its log ----

    private static string? HeroicLog(string config)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dir = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Heroic", "logs")
            : OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Logs", "Heroic Games Launcher")
            : config.Contains("com.heroicgameslauncher.hgl", StringComparison.Ordinal) ? Path.Combine(home, ".var", "app", "com.heroicgameslauncher.hgl", ".local", "state", "Heroic", "logs")
            : Path.Combine(!LocalPaths.InFlatpak && Environment.GetEnvironmentVariable("XDG_STATE_HOME") is { Length: > 0 } s ? s : Path.Combine(home, ".local", "state"), "Heroic", "logs");
        string file = Path.Combine(dir, "heroic.log");
        try { if (!File.Exists(file) || DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromMinutes(3)) return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return Text(file, 128 << 10);
    }

    /// <summary>Its queue, and its log if that's fresh. Public for tests.</summary>
    public static IReadOnlyList<GameDownload> Heroic(string? queue, string? log, DateTime now)
    {
        var list = new List<GameDownload>();
        if (queue is null) return list;
        try
        {
            using var doc = JsonDocument.Parse(queue);
            if (!doc.RootElement.TryGetProperty("queue", out var q) || q.ValueKind != JsonValueKind.Array) return list;
            foreach (var e in q.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                if (OwnedGames.Text(p, "appName") is not { Length: > 0 } app || OwnedGames.Text(p, "runner") is not { Length: > 0 } runner || runner == "steam") continue;
                string? title = p.TryGetProperty("gameInfo", out var g) && g.ValueKind == JsonValueKind.Object ? OwnedGames.Text(g, "title") : null;
                if (title is null or "") continue;
                bool update = OwnedGames.Text(e, "type") == "update";
                long? total = p.TryGetProperty("sizeBytes", out var sz) && sz.TryGetInt64(out long bytes) && bytes > 0 ? bytes : null;
                // Only the first in its queue downloads, and Heroic keeps a paused one there: without fresh news of it, it's waiting.
                var d = new GameDownload($"heroic:{runner}:{app}", title, LocalStore.Heroic, e.TryGetProperty("pausedAt", out _) ? DownloadState.Paused : DownloadState.Queued, update);
                if (log is not null && HeroicSays(log, title, now) is { } said)
                    d = d with
                    {
                        State = DownloadState.Downloading, Percent = said.Percent, Speed = said.Speed, Left = said.Left, Total = total,
                        Done = total is { } t ? (long)(t * said.Percent) : null,
                    };
                list.Add(d);
            }
        }
        catch (JsonException) { } // being written
        return list;
    }

    private static (double Percent, double? Speed, TimeSpan? Left)? HeroicSays(string log, string title, DateTime now)
    {
        (double, double?, TimeSpan?)? found = null;
        foreach (Match m in HeroicLine().Matches(log))
        {
            if (m.Groups["title"].Value != title) continue;
            if (!TimeSpan.TryParse(m.Groups["at"].Value, CultureInfo.InvariantCulture, out var at)) continue;
            var ago = now.TimeOfDay - at;
            if (ago < TimeSpan.Zero) ago += TimeSpan.FromDays(1);
            if (ago > TimeSpan.FromMinutes(2)) { found = null; continue; }
            if (!double.TryParse(m.Groups["pc"].Value, CultureInfo.InvariantCulture, out var pc)) continue;
            found = (Math.Clamp(pc / 100, 0, 1), double.TryParse(m.Groups["mb"].Value, CultureInfo.InvariantCulture, out var mb) && mb > 0 ? mb * 1024 * 1024 : null,
                TimeSpan.TryParse(m.Groups["eta"].Value, CultureInfo.InvariantCulture, out var eta) && eta > TimeSpan.Zero ? eta : null);
        }
        return found;
    }

    // (14:03:07) [INFO]:    [Legendary]:    Progress for Celeste: 41.2%/512.3/00:01:12 Down: 12.5MB/s / Disk: 40MB/s
    [GeneratedRegex(@"^\((?<at>\d\d:\d\d:\d\d)\).*?Progress for (?<title>.+): (?<pc>[\d.]+)%/[\d.]+/(?<eta>\d\d:\d\d:\d\d)\s+Down: (?<mb>[\d.]+)MB/s", RegexOptions.Multiline)]
    private static partial Regex HeroicLine();

    // ---- How it's said ----

    /// <summary>"Downloading 42%", "Paused at 42%", "Updating 42%", "Installing".</summary>
    public static string Short(GameDownload d)
    {
        string pc = d.Percent is { } p ? (d.State == DownloadState.Paused ? " at " : d.About ? " about " : " ") + (int)Math.Floor(p * 100 + 1e-6) + "%" : "";
        return d.State switch
        {
            DownloadState.Queued => "Waiting to " + (d.Update ? "update" : "download"),
            DownloadState.Paused => "Paused" + pc,
            DownloadState.Installing => (d.Update ? "Updating" : "Installing") + pc,
            _ => (d.Update ? "Updating" : "Downloading") + pc,
        };
    }

    /// <summary>"3.1 of 12 GB · 24 MB/s · about 6 min left".</summary>
    public static string Detail(GameDownload d)
    {
        var parts = new List<string>();
        if (d is { Done: { } done, Total: { } total }) parts.Add(Size(done, total));
        if (d.State == DownloadState.Downloading)
        {
            if (d.Speed is { } s) parts.Add($"{s / 1e6:0.#} MB/s");
            var left = d.Left ?? (d is { Done: { } a, Total: { } b, Speed: > 1000 } ? TimeSpan.FromSeconds((b - a) / d.Speed.Value) : null);
            if (left is { } l) parts.Add(l.TotalMinutes < 1.5 ? "about a minute left" : l.TotalMinutes < 90 ? $"about {Math.Round(l.TotalMinutes)} min left" : $"about {Math.Round(l.TotalHours)} h left");
        }
        return string.Join(" · ", parts);
    }

    private static string Size(long done, long total) => total >= 1_000_000_000 ? $"{done / 1e9:0.#} of {total / 1e9:0.#} GB" : $"{done / 1e6:0} of {Math.Max(1, total / 1e6):0} MB";
}

/// <summary>
/// Windows' own queue of Microsoft Store and Xbox app installs (AppInstallManager). Microsoft's documentation keeps it for
/// its own apps; where Windows refuses, there's simply nothing to show. Only ever read: nothing is started or changed.
/// </summary>
public static unsafe partial class WindowsStoreQueue
{
    private static bool _refused;

    public static IReadOnlyList<GameDownload> Read(IReadOnlyList<InstalledGame> installed)
    {
        var list = new List<GameDownload>();
        if (_refused || !OperatingSystem.IsWindows()) return list;
        int init = RoInitialize(1);
        IntPtr name = IntPtr.Zero, inspectable = IntPtr.Zero, manager = IntPtr.Zero, items = IntPtr.Zero;
        try
        {
            const string cls = "Windows.ApplicationModel.Store.Preview.InstallControl.AppInstallManager";
            var iid = new Guid("9353e170-8441-4b45-bd72-7c2fa925beee");
            if (WindowsCreateString(cls, cls.Length, out name) < 0 || RoActivateInstance(name, out inspectable) < 0
                || System.Runtime.InteropServices.Marshal.QueryInterface(inspectable, in iid, out manager) < 0 || Ptr(manager, 6, out items) < 0) { _refused = true; return list; }
            uint count = 0;
            if (((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)V(items, 7))(items, &count) < 0) return list;
            for (uint i = 0; i < count && i < 64; i++)
            {
                IntPtr raw = IntPtr.Zero, item = IntPtr.Zero, status = IntPtr.Zero, statusRaw = IntPtr.Zero;
                try
                {
                    if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)V(items, 6))(items, i, &raw) < 0) continue;
                    var itemId = new Guid("49d3dfab-168a-4cbf-a93a-9e448c82737d");
                    var statusId = new Guid("936dccfa-2450-4126-88b1-6127a644dd5c");
                    if (System.Runtime.InteropServices.Marshal.QueryInterface(raw, in itemId, out item) < 0) continue;
                    string family = Str(item, 7);
                    int type = 0, state = 0; byte mine = 0; ulong size = 0, got = 0; double pc = 0;
                    if (Get(item, 8, &type) < 0 || Get(item, 9, &mine) < 0 || Ptr(item, 10, out statusRaw) < 0) continue;
                    if (System.Runtime.InteropServices.Marshal.QueryInterface(statusRaw, in statusId, out status) < 0) continue;
                    if (Get(status, 6, &state) < 0 || Get(status, 7, &size) < 0 || Get(status, 8, &got) < 0 || Get(status, 9, &pc) < 0) continue;
                    if (Item(family, type == 1, mine != 0, state, size, got, pc, installed) is { } d) list.Add(d);
                }
                finally { foreach (var p in new[] { status, statusRaw, item, raw }) Release(p); }
            }
        }
        finally
        {
            foreach (var p in new[] { items, manager, inspectable }) Release(p);
            if (name != IntPtr.Zero) WindowsDeleteString(name);
            if (init >= 0) RoUninitialize();
        }
        return list;
    }

    /// <summary>
    /// What one entry is (null: not a game's, as far as can be told, or it's over). Installed games' updates are known by
    /// their package; anything new counts only if you asked for it. Public for tests.
    /// </summary>
    public static GameDownload? Item(string family, bool update, bool mine, int state, ulong size, ulong got, double percent, IReadOnlyList<InstalledGame> installed)
    {
        string package = family.Split('_')[0];
        if (package.Length == 0 || state is 6 or 7 or 9 or < 0 or > 13) return null; // done, cancelled, failed
        var have = installed.FirstOrDefault(g => g.Id.Equals("xboxapp:" + package, StringComparison.OrdinalIgnoreCase));
        if (have is null && (update || !mine)) return null; // an app's update, or something Windows does by itself
        var s = state switch { 3 or 4 => DownloadState.Downloading, 5 => DownloadState.Installing, 8 or 10 or 11 or 12 => DownloadState.Paused, _ => DownloadState.Queued };
        bool bytes = size > 0 && got <= size && size < long.MaxValue;
        return new("xboxapp:" + package, have?.Title ?? Name(package), LocalStore.Xbox, s, update || have is not null,
            percent is > 0 and <= 100 ? percent / 100 : bytes ? (double)got / size : null, bytes ? (long)got : null, bytes ? (long)size : null);
    }

    /// <summary>"Publisher.HaloInfinite" → "Halo Infinite", as near as a package's name gets. Public for tests.</summary>
    public static string Name(string package)
    {
        string n = package[(package.LastIndexOf('.') + 1)..];
        return n.Count(char.IsDigit) > n.Length / 3 || n.Length < 3 ? "A game from the Xbox app" : Words().Replace(n, " ");
    }

    [GeneratedRegex("(?<=[a-z])(?=[A-Z0-9])|(?<=[0-9])(?=[A-Z][a-z])")] private static partial Regex Words();

    private static IntPtr V(IntPtr o, int slot) => ((IntPtr*)*(IntPtr*)o)[slot];
    private static int Get<T>(IntPtr o, int slot, T* to) where T : unmanaged => ((delegate* unmanaged[Stdcall]<IntPtr, void*, int>)V(o, slot))(o, to);
    private static int Ptr(IntPtr o, int slot, out IntPtr to) { IntPtr p = IntPtr.Zero; int r = ((delegate* unmanaged[Stdcall]<IntPtr, void*, int>)V(o, slot))(o, &p); to = p; return r < 0 || p == IntPtr.Zero ? -1 : r; }
    private static string Str(IntPtr o, int slot)
    {
        IntPtr h = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, void*, int>)V(o, slot))(o, &h) < 0 || h == IntPtr.Zero) return "";
        char* c = WindowsGetStringRawBuffer(h, out uint n);
        string s = new(c, 0, (int)n);
        WindowsDeleteString(h);
        return s;
    }
    private static void Release(IntPtr p) { if (p != IntPtr.Zero) System.Runtime.InteropServices.Marshal.Release(p); }

    [System.Runtime.InteropServices.DllImport("combase.dll")] private static extern int RoInitialize(int type);
    [System.Runtime.InteropServices.DllImport("combase.dll")] private static extern void RoUninitialize();
    [System.Runtime.InteropServices.DllImport("combase.dll")] private static extern int RoActivateInstance(IntPtr cls, out IntPtr instance);
    [System.Runtime.InteropServices.DllImport("combase.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int WindowsCreateString(string s, int length, out IntPtr h);
    [System.Runtime.InteropServices.DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr h);
    [System.Runtime.InteropServices.DllImport("combase.dll")] private static extern char* WindowsGetStringRawBuffer(IntPtr h, out uint length);
}
