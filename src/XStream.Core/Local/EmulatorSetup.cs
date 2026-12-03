using System.IO.Compression;
using System.Runtime.InteropServices;
using XStream.Core.Handheld;

namespace XStream.Core.Local;

/// <summary>
/// Installing an emulator for you, when you ask: through the system's own package manager, from the emulator's official
/// package (winget on Windows, Flathub on Linux and the Deck, Homebrew on a Mac). Where there's none that's up to date, its
/// own site is opened instead. RetroArch's cores come from its own servers, as its Core Downloader gets them. Vexel carries
/// no emulators, no games, no firmware and no keys. Emulators of consoles still on sale aren't offered, only recognised.
/// </summary>
public static class EmulatorSetup
{
    /// <param name="Package">Its package here (null: only its site).</param>
    public sealed record Offer(string Id, string Name, string Plays, string? Package, string Site);

    private static readonly (string Id, string Name, string Plays, string? Winget, string? Flathub, string? Cask, string Site)[] All =
    [
        ("retroarch", "RetroArch", "Most older consoles", "Libretro.RetroArch", "org.libretro.RetroArch", "retroarch", "https://www.retroarch.com/?page=platforms"),
        ("dolphin", "Dolphin", "GameCube, Wii", null, "org.DolphinEmu.dolphin-emu", "dolphin", "https://dolphin-emu.org/download/"), // winget's is from 2016
        ("pcsx2", "PCSX2", "PlayStation 2", "PCSX2Team.PCSX2", "net.pcsx2.PCSX2", "pcsx2", "https://pcsx2.net/downloads/"),
        ("duckstation", "DuckStation", "PlayStation", "Stenzek.DuckStation", null, null, "https://www.duckstation.org/"),
        ("ppsspp", "PPSSPP", "PSP", "PPSSPPTeam.PPSSPP", "org.ppsspp.PPSSPP", "ppsspp-emulator", "https://www.ppsspp.org/download/"),
        ("cemu", "Cemu", "Wii U", "Cemu.Cemu", "info.cemu.Cemu", "cemu", "https://cemu.info/"),
        ("xemu", "xemu", "Original Xbox", "xemu-project.xemu", "app.xemu.xemu", "xemu", "https://xemu.app/"),
        ("flycast", "Flycast", "Dreamcast", null, "org.flycast.Flycast", null, "https://github.com/flyinghead/flycast/releases"),
        ("mgba", "mGBA", "Game Boy, Color, Advance", null, "io.mgba.mGBA", "mgba-app", "https://mgba.io/downloads.html"),
        ("melonds", "melonDS", "Nintendo DS", "melonDS.melonDS", "net.kuribo64.melonDS", null, "https://melonds.kuribo64.net/downloads.php"),
    ];

    public static IReadOnlyList<Offer> Offers()
    {
        bool manager = Manager is not null;
        return All.Select(a => new Offer(a.Id, a.Name, a.Plays, !manager ? null : OperatingSystem.IsWindows() ? a.Winget : OperatingSystem.IsMacOS() ? a.Cask : a.Flathub, a.Site)).ToList();
    }

    /// <summary>What installs things here ("winget", "Flathub", "Homebrew"; null: nothing).</summary>
    public static string? ManagerName => Manager is null ? null : OperatingSystem.IsWindows() ? "winget" : OperatingSystem.IsMacOS() ? "Homebrew" : "Flathub";

    private static string? Manager
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe") is var w && File.Exists(w) ? w : null;
            if (OperatingSystem.IsMacOS()) return new[] { "/opt/homebrew/bin/brew", "/usr/local/bin/brew" }.FirstOrDefault(File.Exists);
            if (HostShell.InFlatpak) return "flatpak";
            return new[] { "/usr/bin/flatpak", "/usr/local/bin/flatpak" }.FirstOrDefault(File.Exists);
        }
    }

    /// <summary>The steps, as programs and their arguments. Public for tests.</summary>
    public static IReadOnlyList<(string File, string[] Args)> Steps(string manager, string package, bool windows, bool mac) =>
        windows ? [(manager, ["install", "--id", package, "--exact", "--source", "winget", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"])]
        : mac ? [(manager, ["install", "--cask", package])]
        : [(manager, ["remote-add", "--user", "--if-not-exists", "flathub", "https://dl.flathub.org/repo/flathub.flatpakrepo"]),
           (manager, ["install", "--user", "--noninteractive", "-y", "flathub", package])];

    /// <summary>Installs it. Null when it worked, else why not. Off the UI thread; takes minutes.</summary>
    public static string? Install(Offer o, Action<string>? log = null)
    {
        if (Manager is not { } manager || o.Package is not { } package) return "nothing here can install it";
        foreach (var (file, args) in Steps(manager, package, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()))
        {
            log?.Invoke($"Emulators: {Path.GetFileName(file)} {string.Join(' ', args)}");
            var r = HostShell.RunOnHost(file, args, 30 * 60_000);
            if (r is null) return "it couldn't be started";
            log?.Invoke($"Emulators: finished with {r.Value.Code}");
            // winget: 0x8A15002B, nothing newer: it's here already.
            if (r.Value.Code == 0 || OperatingSystem.IsWindows() && unchecked((uint)r.Value.Code) == 0x8A15002B) continue;
            log?.Invoke(r.Value.Output.Length > 600 ? r.Value.Output[^600..] : r.Value.Output);
            return r.Value.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 3) is { } last ? last.Length > 160 ? last[..160] : last : "it stopped with an error";
        }
        return null;
    }

    // ---- RetroArch's cores ----

    /// <summary>Where RetroArch's own downloader gets a core for this computer (null: none for it). Public for tests.</summary>
    public static string? CoreUrl(string core, bool windows, bool mac, Architecture arch)
    {
        string? at = windows ? arch == Architecture.X64 ? "windows/x86_64" : null
            : mac ? arch == Architecture.Arm64 ? "apple/osx/arm64" : "apple/osx/x86_64"
            : arch == Architecture.X64 ? "linux/x86_64" : null;
        return at is null ? null : $"https://buildbot.libretro.com/nightly/{at}/latest/{core}_libretro.{(windows ? "dll" : mac ? "dylib" : "so")}.zip";
    }

    /// <summary>The cores these systems' games need that RetroArch hasn't got: the best for each.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<EmulatedSystem> systems, Emulators emulators) =>
        emulators.HasRetroArch ? systems.Where(s => s.Cores.Length > 0 && emulators.For(s) is null).Select(s => s.Cores[0]).Distinct().ToList() : [];

    /// <summary>Downloads cores into RetroArch. How many it got, and why any weren't.</summary>
    public static async Task<(int Got, string? Problem)> GetCoresAsync(IReadOnlyList<string> cores, Emulators emulators, Action<string>? say = null, HttpClient? http = null)
    {
        if (emulators.CoreHome is not { } home) return (0, "RetroArch's folder for cores wasn't found. Open RetroArch once, then try again.");
        using var mine = http is null ? new HttpClient { Timeout = TimeSpan.FromMinutes(5) } : null;
        int got = 0;
        string? problem = null;
        foreach (var core in cores)
        {
            if (CoreUrl(core, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), RuntimeInformation.ProcessArchitecture) is not { } url) return (got, "there are no cores for this kind of computer");
            say?.Invoke($"Getting {core} ({got + 1} of {cores.Count})…");
            try
            {
                using var zip = new ZipArchive(new MemoryStream(await (http ?? mine!).GetByteArrayAsync(url)));
                string name = Path.GetFileNameWithoutExtension(url);
                // Only the one file it should hold, by name: nothing in the archive chooses where it goes.
                if (zip.GetEntry(name) is not { } entry) { problem = $"{core}'s download wasn't as expected"; continue; }
                string temp = Path.Combine(Config.AppPaths.Root, name);
                entry.ExtractToFile(temp, overwrite: true);
                if (HostShell.InFlatpak)
                {
                    // ~/.var/app/<Vexel>/… is the same place outside the sandbox; RetroArch's own folder is only readable in here.
                    string outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".var", "app", Environment.GetEnvironmentVariable("FLATPAK_ID")!, ".xstream", name);
                    var r = HostShell.Run("sh", ["-c", "mkdir -p \"$2\" && cp -f \"$1\" \"$2/\"", "sh", outside, home], 20_000);
                    File.Delete(temp);
                    if (r is not { Code: 0 }) { problem = "couldn't write to RetroArch's folder"; continue; }
                }
                else { Directory.CreateDirectory(home); File.Move(temp, Path.Combine(home, name), overwrite: true); }
                got++;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidDataException or IOException or UnauthorizedAccessException) { problem = $"{core}: {e.Message}"; }
        }
        return (got, problem);
    }
}
