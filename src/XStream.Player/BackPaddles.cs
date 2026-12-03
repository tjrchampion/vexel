using XStream.Core.Config;
using XStream.Core.Handheld;

namespace XStream.Player;

/// <summary>This handheld's back buttons, for the stream's input thread (one stream per process). Read at 100 Hz at most.</summary>
internal static class BackPaddles
{
    private static readonly bool Ally = AppSettings.Load().AllyBackButtons;
    private static readonly BackButtons? Buttons = HandheldDevice.Current is null ? null : new BackButtons(() => Ally);
    private static long _next;
    private static byte _held;

    public static byte Read()
    {
        if (Buttons is null) return 0;
        long now = Environment.TickCount64;
        if (now < _next) return _held;
        _next = now + 10;
        return _held = Buttons.Read();
    }
}
