namespace XStream.Player;

/// <summary>
/// The stream and the launcher about a voice party (which the launcher runs): notices to show over the game ("notice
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

    /// <summary>A line from the launcher: true if it was a notice.</summary>
    public static bool Handle(string line)
    {
        if (!line.StartsWith(NoticeWord, StringComparison.Ordinal)) return false;
        var p = line[NoticeWord.Length..].Split('\t', 2);
        _overlay?.ShowMessageToast(p[0].Trim(), p.Length > 1 ? p[1].Trim() : "", 6000);
        return true;
    }

    /// <summary>The microphone key or button went down or up; <paramref name="muted"/> is what it did to the stream's own microphone, if that's in use.</summary>
    public static void Mic(bool down, bool? muted = null) =>
        Emit?.Invoke(new PlayerEvent { Type = "mic", Message = muted is { } m ? m ? "muted" : "unmuted" : down ? "down" : "up" });
}
