namespace XStream.Player;

/// <summary>
/// The stream and the launcher about a voice party (which the launcher runs): Vexel's own menu over the stream, notices to show over the game ("notice
/// &lt;name&gt;\t&lt;text&gt;" on stdin), and the microphone key or button, which mutes the party too. One stream per process.
/// </summary>
public static class StreamLink
{
    public const string NoticeWord = "notice ";
    private static volatile StreamOverlay? _overlay;

    /// <summary>Sends the launcher an event (set by <see cref="PlayerHost"/>).</summary>
    public static Action<PlayerEvent>? Emit { get; set; }
    internal static void Use(StreamOverlay overlay) => _overlay = overlay;

    public static string NoticeLine(string name, string text) => NoticeWord + OneLine(name) + "\t" + OneLine(text);
    private static string OneLine(string s) => new(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static volatile bool _vexelMenu;
    /// <summary>Asks the launcher for Vexel's menu over the stream (or to close it). False: it doesn't show one here.</summary>
    public static bool AskForMenu()
    {
        if (!_vexelMenu || Emit is null) return false;
        Emit(new PlayerEvent { Type = "menu" });
        return true;
    }

    /// <summary>A line from the launcher: true if it was for the overlay.</summary>
    public static bool Handle(string line)
    {
        switch (line)
        {
            case "vexel-menu on": _vexelMenu = true; return true;
            case "vexel-menu off": _vexelMenu = false; return true;
            case "hold on": _overlay?.Hold(true); return true;
            case "hold off": _overlay?.Hold(false); return true;
            case "own-menu": _overlay?.OpenOwnMenu(); return true;
            case "browse": _overlay?.Browse(); return true;
            case "leave": _overlay?.Leave(); return true;
            case "key stats": _overlay?.OnKey(0x4000003C); return true;
            case "key mini": _overlay?.OnKey(0x40000041); return true;
            case "key clip": _overlay?.OnKey(0x40000043); return true;
            case "key shot": _overlay?.OnKey(0x40000045); return true;
        }
        if (!line.StartsWith(NoticeWord, StringComparison.Ordinal)) return false;
        var p = line[NoticeWord.Length..].Split('\t', 2);
        _overlay?.ShowMessageToast(p[0].Trim(), p.Length > 1 ? p[1].Trim() : "", 6000);
        return true;
    }

    /// <summary>The microphone key or button went down or up; <paramref name="muted"/> is what it did to the stream's own microphone, if that's in use.</summary>
    public static void Mic(bool down, bool? muted = null) =>
        Emit?.Invoke(new PlayerEvent { Type = "mic", Message = muted is { } m ? m ? "muted" : "unmuted" : down ? "down" : "up" });
}
