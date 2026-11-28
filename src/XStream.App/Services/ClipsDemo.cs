using SkiaSharp;
using XStream.Core.Captures;
using XStream.Core.Video;
using XStream.Player;

namespace XStream.App.Services;

/// <summary>
/// Sample captures for the Clips page's demo and README picture (XSTREAM_DEMO_CLIPS=folder): drawn scenes for three
/// made-up games, saved the way the stream saves them (PNG screenshots; MP4 clips from the test pattern encoder, with
/// notes and some thumbnails). No console, no real game pictures, no personal details.
/// </summary>
public static class ClipsDemo
{
    private const int W = 1280, H = 720;

    /// <summary>Fills <paramref name="folder"/> with sample captures, unless it already has some.</summary>
    public static void EnsureSamples(string folder)
    {
        Directory.CreateDirectory(folder);
        if (CaptureLibrary.Scan([folder]).Count > 0) return;
        var day = new DateTime(2026, 11, 28, 21, 0, 0);
        Shot(folder, "Skyline Rally", Rally, 0, day.AddMinutes(-4));
        Clip(folder, "Skyline Rally", Rally, 30, day.AddMinutes(-10), achievement: "Photo Finish");
        Clip(folder, "Skyline Rally", Rally, 30, day.AddMinutes(-25));
        Shot(folder, "Skyline Rally", Rally, 3, day.AddMinutes(-40));
        Clip(folder, "Hollow Keep", Keep, 20, day.AddHours(-20), thumbnail: false);
        Shot(folder, "Hollow Keep", Keep, 1, day.AddHours(-21));
        Clip(folder, "Hollow Keep", Keep, 25, day.AddHours(-22), achievement: "Into the Dark");
        Shot(folder, "Starfall Tactics", Space, 0, day.AddDays(-2));
        Clip(folder, "Starfall Tactics", Space, 15, day.AddDays(-2).AddMinutes(-30));
        Shot(folder, "Starfall Tactics", Space, 2, day.AddDays(-2).AddHours(-1));
        // An older screenshot from before captures had notes: filed under "Other".
        Screenshots.SaveTo(Draw(Space, 4), W, H, Path.Combine(folder, "Vexel Living Room 2026-11-20 18.30.00.png"));
    }

    private static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd HH.mm.ss");

    private static void Shot(string folder, string game, Action<SKCanvas, int> scene, int variant, DateTime at)
    {
        var path = Path.Combine(folder, $"Vexel Living Room {Stamp(at)}.png");
        Screenshots.SaveTo(Draw(scene, variant), W, H, path);
        CaptureFiles.Write(path, new CaptureInfo { Kind = CaptureKind.Screenshot, Game = game, Console = "Living Room", At = at, Width = W, Height = H });
        File.SetLastWriteTime(path, at);
    }

    private static void Clip(string folder, string game, Action<SKCanvas, int> scene, int seconds, DateTime at, string? achievement = null, bool thumbnail = true)
    {
        var path = Path.Combine(folder, achievement is null ? $"Vexel Living Room {Stamp(at)}.mp4" : $"Vexel Achievement - {achievement} {Stamp(at)}.mp4");
        const int fps = 30, gop = 150; // a keyframe every 5 s, each a new moment of the scene
        byte[]? last = null;
        var annexB = TestPattern.Pictures(W / 16, H / 16, seconds * fps, gop, k => last = Draw(scene, k));
        var frames = new List<ClipFrame>();
        var cur = new MemoryStream();
        bool slice = false, key = false;
        void Flush()
        {
            if (cur.Length > 0) frames.Add(new ClipFrame(cur.ToArray(), frames.Count * 1000.0 / fps, key));
            cur = new MemoryStream(); slice = false; key = false;
        }
        foreach (var nal in Mp4Writer.Nals(annexB))
        {
            int type = nal.Span[0] & 0x1F;
            if (type == 7 || (type is 1 or 5 && slice)) Flush();
            key |= type == 5;
            slice |= type is 1 or 5;
            cur.Write([0, 0, 0, 1]);
            cur.Write(nal.Span);
        }
        Flush();
        using (var f = File.Create(path)) Mp4Writer.Write(f, frames, []);
        CaptureFiles.Write(path, new CaptureInfo
        {
            Kind = achievement is null ? CaptureKind.Clip : CaptureKind.Achievement, Game = game, Console = "Living Room",
            Achievement = achievement, Gamerscore = achievement is null ? null : 30, Seconds = seconds, At = at,
        });
        if (thumbnail && last is not null) Screenshots.SaveThumbnail(last, W, H, path);
        File.SetLastWriteTime(path, at);
    }

    private static byte[] Draw(Action<SKCanvas, int> scene, int variant)
    {
        using var bmp = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var c = new SKCanvas(bmp)) scene(c, variant);
        return bmp.Bytes;
    }

    private static SKPaint Fill(SKColor c) => new() { Color = c, IsAntialias = true, Style = SKPaintStyle.Fill };

    private static void Sky(SKCanvas c, SKColor top, SKColor bottom, float height = H)
    {
        using var p = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(0, height), [top, bottom], SKShaderTileMode.Clamp) };
        c.DrawRect(0, 0, W, H, p);
    }

    private static void Ridge(SKCanvas c, float baseY, float amp, float freq, float phase, SKColor colour)
    {
        using var path = new SKPath();
        path.MoveTo(0, H);
        for (int x = 0; x <= W; x += 8)
            path.LineTo(x, baseY - amp * (float)(Math.Sin(x * freq + phase) * 0.6 + Math.Sin(x * freq * 2.7 + phase * 1.3) * 0.4));
        path.LineTo(W, H);
        path.Close();
        using var p = Fill(colour);
        c.DrawPath(path, p);
    }

    // A sunset drive: low sun, layered hills, a road to the horizon.
    private static void Rally(SKCanvas c, int k)
    {
        Sky(c, new SKColor(0x2B, 0x1E, 0x5C), new SKColor(0xFF, 0x9E, 0x5E), H * 0.62f);
        using (var sun = Fill(new SKColor(0xFF, 0xD8, 0x8A))) c.DrawCircle(300 + k * 140, 330 + k * 12, 70, sun);
        Ridge(c, 420, 60, 0.004f, k * 0.7f, new SKColor(0x7A, 0x3E, 0x6B));
        Ridge(c, 470, 45, 0.007f, k * 1.1f + 2, new SKColor(0x4A, 0x26, 0x52));
        using (var ground = Fill(new SKColor(0x22, 0x18, 0x2E))) c.DrawRect(0, 500, W, H - 500, ground);
        using var road = new SKPath();
        road.MoveTo(W / 2f - 40, 500); road.LineTo(W / 2f + 40, 500); road.LineTo(W / 2f + 520, H); road.LineTo(W / 2f - 520, H); road.Close();
        using (var asphalt = Fill(new SKColor(0x3A, 0x34, 0x40))) c.DrawPath(road, asphalt);
        using var line = Fill(new SKColor(0xFF, 0xE2, 0x9A));
        for (int i = 0; i < 6; i++)
        {
            float t = ((i + k * 0.35f) % 6) / 6f, y = 505 + t * t * 215, w = 3 + t * 14, h = 6 + t * 40;
            c.DrawRect(W / 2f - w / 2, y, w, h, line);
        }
    }

    // A castle on a hill at night, under a moon.
    private static void Keep(SKCanvas c, int k)
    {
        Sky(c, new SKColor(0x0B, 0x10, 0x2A), new SKColor(0x3B, 0x2F, 0x6E));
        var rnd = new Random(7);
        using (var star = Fill(new SKColor(0xE8, 0xEC, 0xFF, 0xC0)))
            for (int i = 0; i < 120; i++) c.DrawCircle(rnd.Next(W), rnd.Next(420), (float)rnd.NextDouble() * 1.6f + 0.4f, star);
        using (var moon = Fill(new SKColor(0xF2, 0xEE, 0xD8))) c.DrawCircle(960 - k * 60, 150 + k * 10, 54, moon);
        Ridge(c, 520, 50, 0.003f, 1 + k * 0.4f, new SKColor(0x1A, 0x16, 0x3A));
        using var stone = Fill(new SKColor(0x0F, 0x0C, 0x22));
        float cx = 560 + k * 30;
        c.DrawRect(cx - 160, 330, 320, 200, stone);
        foreach (float tx in new[] { cx - 200, cx + 140 })
        {
            c.DrawRect(tx, 250, 60, 280, stone);
            for (int i = 0; i < 3; i++) c.DrawRect(tx + i * 24, 236, 14, 16, stone);
        }
        for (int i = 0; i < 9; i++) c.DrawRect(cx - 160 + i * 38, 316, 20, 16, stone);
        using var lit = Fill(new SKColor(0xFF, 0xC8, 0x5A));
        c.DrawRect(cx - 20, 400, 40, 60, lit);
        c.DrawRect(cx - 186, 300, 12, 20, lit);
        Ridge(c, 640, 30, 0.006f, k, new SKColor(0x08, 0x07, 0x14));
    }

    // A ringed planet over a hex grid, deep space.
    private static void Space(SKCanvas c, int k)
    {
        Sky(c, new SKColor(0x05, 0x08, 0x14), new SKColor(0x10, 0x24, 0x3A));
        var rnd = new Random(3);
        using (var star = Fill(new SKColor(0xFF, 0xFF, 0xFF, 0xB0)))
            for (int i = 0; i < 200; i++) c.DrawCircle(rnd.Next(W), rnd.Next(H), (float)rnd.NextDouble() * 1.4f + 0.3f, star);
        float px = 820 - k * 50, py = 280 + k * 8;
        using (var planet = new SKPaint { IsAntialias = true, Shader = SKShader.CreateRadialGradient(new SKPoint(px - 60, py - 60), 260,
                   [new SKColor(0x6A, 0xD8, 0xC8), new SKColor(0x1D, 0x5E, 0x7A), new SKColor(0x08, 0x1A, 0x2A)], SKShaderTileMode.Clamp) })
            c.DrawCircle(px, py, 180, planet);
        using (var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 14, Color = new SKColor(0xD8, 0xC8, 0x8E, 0xC0) })
        {
            c.Save(); c.RotateDegrees(-14, px, py);
            c.DrawOval(px, py, 300, 64, ring);
            c.Restore();
        }
        using var grid = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, Color = new SKColor(0x3D, 0xDC, 0x97, 0x50) };
        for (int row = 0; row < 5; row++)
            for (int col = 0; col < 14; col++)
            {
                float hx = 60 + col * 90 + (row % 2) * 45, hy = 520 + row * 52;
                using var hex = new SKPath();
                for (int i = 0; i < 6; i++)
                {
                    double a = Math.PI / 3 * i + Math.PI / 6;
                    float x = hx + 30 * (float)Math.Cos(a), y = hy + 30 * 0.55f * (float)Math.Sin(a);
                    if (i == 0) hex.MoveTo(x, y); else hex.LineTo(x, y);
                }
                hex.Close();
                c.DrawPath(hex, grid);
            }
        using var unit = Fill(new SKColor(0xFF, 0x8A, 0x5C));
        c.DrawCircle(330 + k * 45, 572, 12, unit);
        using var ally = Fill(new SKColor(0x6A, 0xB0, 0xFF));
        c.DrawCircle(600 - k * 30, 624, 12, ally);
    }
}
