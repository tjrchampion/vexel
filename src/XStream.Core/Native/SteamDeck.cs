namespace XStream.Core.Native;

/// <summary>Is this a Steam Deck (or another machine running Steam's Game Mode)? Used for a few defaults.</summary>
public static class SteamDeck
{
    private static readonly Lazy<bool> Detected = new(Detect);

    /// <summary>True on Valve's own hardware, or inside Game Mode (gamescope), where everything is full screen anyway.</summary>
    public static bool IsDeckOrGameMode => Detected.Value;

    private static bool Detect()
    {
        if (!OperatingSystem.IsLinux()) return false;
        // Steam sets SteamDeck=1 for everything it starts on a Deck; Game Mode runs under gamescope.
        if (Environment.GetEnvironmentVariable("SteamDeck") == "1") return true;
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") is { } d && d.Contains("gamescope", StringComparison.OrdinalIgnoreCase)) return true;
        try { return File.ReadAllText("/sys/devices/virtual/dmi/id/board_vendor").Trim() == "Valve"; }
        catch { return false; }
    }
}
