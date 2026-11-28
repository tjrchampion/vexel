using SkiaSharp;
using XStream.Core.Config;

namespace XStream.Player;

/// <summary>
/// Play together voice chat in the overlay: who's talking (a small card over the game, bottom left above the mic
/// light), the speaker icons in the host's panel, and the two menu items (Voice chat: Off / On / Push to talk, and
/// Voice volume) on the Sound tab of the host's and the guest's menus.
/// </summary>
public sealed partial class StreamOverlay
{
    private string[] _talking = [];

    /// <summary>The friends talking right now (empty: nobody). Any thread.</summary>
    public void SetTalking(IReadOnlyList<string> names)
    {
        lock (_gate)
        {
            if (names.SequenceEqual(_talking)) return;
            _talking = names.ToArray();
            _dirty = true;
        }
    }

    private bool TalkingShown => _together != TogetherMode.None && _talking.Length > 0;

    private static string VoiceLabel(Item item) => item == Item.VoiceChat ? "Voice chat (friends)" : "Voice volume";

    private static string VoiceValue(Item item, AppSettings s) => item == Item.VoiceChat
        ? !s.TogetherVoice ? "Off" : s.PushToTalk ? "Push to talk" : "On"
        : $"{Math.Clamp(s.VoiceVolume, 0, 100)}%";

    /// <summary>Voice chat: Off -> On (open mic) -> Push to talk -> Off. Push to talk is the microphone's, so party chat follows it too.</summary>
    private void ChangeVoice(Item item, int dir, bool activate)
    {
        if (item == Item.VoiceChat)
            Set(s => !s.TogetherVoice ? s with { TogetherVoice = true, PushToTalk = false }
                : !s.PushToTalk ? s with { PushToTalk = true } : s with { TogetherVoice = false, PushToTalk = false });
        else
            Set(s => s with { VoiceVolume = activate ? (s.VoiceVolume >= 100 ? 0 : Math.Min(100, s.VoiceVolume + 10)) : Math.Clamp(s.VoiceVolume + dir * 10, 0, 100) });
    }

    /// <summary>A small speaker: sound waves while <paramref name="talking"/>, a cross when muted.</summary>
    private static void DrawSpeaker(SKCanvas c, float x, float cy, bool talking, bool muted)
    {
        var color = muted ? Bad : talking ? Accent : Faint;
        using (var body = Fill(color))
        {
            using var path = new SKPath();
            path.MoveTo(x - 10, cy - 5); path.LineTo(x - 4, cy - 5); path.LineTo(x + 3, cy - 11);
            path.LineTo(x + 3, cy + 11); path.LineTo(x - 4, cy + 5); path.LineTo(x - 10, cy + 5); path.Close();
            c.DrawPath(path, body);
        }
        using var ink = new SKPaint { Color = color, IsAntialias = true, IsStroke = true, StrokeWidth = 2.5f, StrokeCap = SKStrokeCap.Round };
        if (muted)
        {
            c.DrawLine(x + 8, cy - 6, x + 18, cy + 6, ink);
            c.DrawLine(x + 18, cy - 6, x + 8, cy + 6, ink);
        }
        else if (talking)
        {
            c.DrawArc(new SKRect(x - 2, cy - 7, x + 12, cy + 7), -50, 100, false, ink);
            c.DrawArc(new SKRect(x - 4, cy - 13, x + 20, cy + 13), -50, 100, false, ink);
        }
    }

    /// <summary>Over the game: a card per friend talking, bottom left, above the mic light.</summary>
    private void DrawTalking(SKCanvas c)
    {
        string[] names;
        lock (_gate) names = _talking;
        if (names.Length == 0) return;
        using var f = Font(Bold, 24, Text);
        float h = 48, x = 40, y = CanvasHeight - 40 - 52 - 16 - h;
        foreach (var n in names.Take(3).Reverse())
        {
            string label = Trim(n, f, 360);
            float w = 64 + f.MeasureText(label) + 24;
            using (var bg = Fill(new SKColor(0x0C, 0x0E, 0x12, 0xD0))) c.DrawRoundRect(x, y, w, h, h / 2, h / 2, bg);
            using (var ring = new SKPaint { Color = Accent.WithAlpha(0x90), IsStroke = true, StrokeWidth = 2, IsAntialias = true })
                c.DrawRoundRect(x, y, w, h, h / 2, h / 2, ring);
            DrawSpeaker(c, x + 28, y + h / 2, talking: true, muted: false);
            c.DrawText(label, x + 58, y + h / 2 + 9, f);
            y -= h + 10;
        }
    }
}
