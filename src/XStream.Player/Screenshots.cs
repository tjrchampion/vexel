using SkiaSharp;
using XStream.Core.Captures;

namespace XStream.Player;

/// <summary>Saves stream screenshots as PNG in Pictures/XStream.</summary>
public static class Screenshots
{
    public static string Folder
    {
        get
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            if (string.IsNullOrEmpty(pictures)) pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
            return Directory.CreateDirectory(Path.Combine(pictures, "Vexel")).FullName;
        }
    }

    /// <summary>RGBA pixels (as read back from the window) to a PNG file in Pictures/XStream. Returns its path.</summary>
    public static string Save(byte[] rgba, int width, int height, string consoleName)
    {
        string safe = string.Concat(consoleName.Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-')).Trim();
        return SaveTo(rgba, width, height, Path.Combine(Folder, $"Vexel {(safe.Length > 0 ? safe + " " : "")}{DateTime.Now:yyyy-MM-dd HH.mm.ss}.png"));
    }

    /// <summary>
    /// The picture with the stream overlay drawn over it, as it looks on screen (a plain screenshot is the picture only).
    /// For README pictures and layout checks.
    /// </summary>
    public static string SaveWithOverlay(byte[] rgba, int width, int height, XStream.Core.Video.IVideoOverlay? overlay, string path)
    {
        if (overlay is null) return SaveTo(rgba, width, height, path);
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var pic = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, pic.GetPixels(), Math.Min(rgba.Length, info.BytesSize));
        var oinfo = new SKImageInfo(overlay.Width, overlay.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var ov = new SKBitmap(oinfo);
        var px = new byte[oinfo.BytesSize];
        overlay.Render(px, overlay.Width * 4);
        System.Runtime.InteropServices.Marshal.Copy(px, 0, ov.GetPixels(), px.Length);
        using var outBmp = new SKBitmap(info);
        using (var c = new SKCanvas(outBmp))
        {
            c.DrawBitmap(pic, 0, 0);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
            c.DrawBitmap(ov, new SKRect(0, 0, width, height), paint);
        }
        using var data = outBmp.Encode(SKEncodedImageFormat.Png, 100);
        using var f = File.Create(path);
        data.SaveTo(f);
        return path;
    }

    /// <summary>
    /// A small JPEG of the picture (at most <paramref name="maxWidth"/> wide) as a capture's thumbnail, for the Clips
    /// page (see <see cref="CaptureFiles.ThumbnailPath"/>). Best effort: false if it couldn't be written.
    /// </summary>
    public static bool SaveThumbnail(byte[] rgba, int width, int height, string capturePath, int maxWidth = 480)
    {
        try
        {
            var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var bmp = new SKBitmap(info);
            System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bmp.GetPixels(), Math.Min(rgba.Length, info.BytesSize));
            int w = Math.Min(maxWidth, width), h = Math.Max(1, (int)Math.Round(height * (double)w / width));
            using var small = w == width ? bmp : bmp.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque), SKFilterQuality.Medium);
            using var data = small.Encode(SKEncodedImageFormat.Jpeg, 85);
            CaptureFiles.EnsureFolder(capturePath);
            using var f = File.Create(CaptureFiles.ThumbnailPath(capturePath));
            data.SaveTo(f);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NullReferenceException) { return false; }
    }

    public static string SaveTo(byte[] rgba, int width, int height, string path)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var bmp = new SKBitmap(info);
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bmp.GetPixels(), Math.Min(rgba.Length, info.BytesSize));
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        using var f = File.Create(path);
        data.SaveTo(f);
        return path;
    }
}

/// <summary>Where instant-replay clips go: Videos/Vexel (Movies/Vexel on macOS).</summary>
public static class Clips
{
    public static string Folder
    {
        get
        {
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(videos))
                videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsMacOS() ? "Movies" : "Videos");
            return Directory.CreateDirectory(Path.Combine(videos, "Vexel")).FullName;
        }
    }

    public static string NewPath(string consoleName)
    {
        string safe = string.Concat(consoleName.Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-')).Trim();
        return Path.Combine(Folder, $"Vexel {(safe.Length > 0 ? safe + " " : "")}{DateTime.Now:yyyy-MM-dd HH.mm.ss}.mp4");
    }
}

/// <summary>
/// The note saved beside each capture (game, console, achievement, length) so the Clips page can file it under its
/// game. Best effort: a capture without one still shows, under "Other".
/// </summary>
public static class CaptureNotes
{
    public static void Write(string path, CaptureKind kind, string console, string? titleId, string? game,
        double? seconds = null, XStream.Core.Xbox.Achievement? achievement = null, int? width = null, int? height = null)
    {
        try
        {
            CaptureFiles.Write(path, new CaptureInfo
            {
                Kind = kind, Game = game is { Length: > 0 } ? game : null, TitleId = titleId is { Length: > 0 } ? titleId : null,
                Console = console, Achievement = achievement?.Name, Gamerscore = achievement is { Gamerscore: > 0 } a ? a.Gamerscore : null,
                Seconds = seconds is > 0 ? Math.Round(seconds.Value, 2) : null, At = DateTime.Now, Width = width, Height = height,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
