namespace XStream.Core.Native;

/// <summary>Why the launcher opened in couch mode (the full-screen, controller-first layout), or Off.</summary>
public enum CouchStart { Off, CommandLine, Setting, BigPicture, GameMode }

/// <summary>When Vexel starts in couch mode.</summary>
public static class CouchMode
{
    /// <summary>The command-line switch (Vexel --couch), for a shortcut in a TV launcher.</summary>
    public const string Flag = "--couch";

    /// <summary>
    /// In order: --couch on the command line; the "Couch mode" setting; then, unless "Start in couch mode from Steam"
    /// is turned off, Steam's Big Picture (Steam sets SteamTenfoot=1, and SteamGamepadUI=1 in its newer controller
    /// interface, for everything it starts) or Game Mode on a Steam Deck (gamescope). A Deck in desktop mode is
    /// not Game Mode: it opens the usual layout.
    /// </summary>
    public static CouchStart Decide(IReadOnlyList<string> args, bool setting, bool fromSteam, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        if (args.Any(a => a.Equals(Flag, StringComparison.OrdinalIgnoreCase))) return CouchStart.CommandLine;
        if (setting) return CouchStart.Setting;
        if (!fromSteam) return CouchStart.Off;
        if (env("SteamTenfoot") == "1" || env("SteamGamepadUI") == "1") return CouchStart.BigPicture;
        if (env("XDG_CURRENT_DESKTOP") is { } d && d.Contains("gamescope", StringComparison.OrdinalIgnoreCase)) return CouchStart.GameMode;
        if (env("GAMESCOPE_WAYLAND_DISPLAY") is { Length: > 0 }) return CouchStart.GameMode;
        return CouchStart.Off;
    }
}
