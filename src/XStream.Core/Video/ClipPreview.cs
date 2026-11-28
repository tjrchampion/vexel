using XStream.Core.Rtp;

namespace XStream.Core.Video;

/// <summary>
/// Decodes a saved clip's frames for looking at (the Clips page's player, trim preview and thumbnails), with the same
/// decoders the stream uses: VideoToolbox on macOS, FFmpeg elsewhere. Pictures come back in system memory. Going to
/// any frame decodes from the keyframe before it. One thread at a time.
/// </summary>
public sealed class ClipPreview : IDisposable
{
    private readonly VideoDecoder _decoder;
    private int _next = -1; // the frame a plain Decode(next) can continue with, without going back to a keyframe

    public Mp4Reader Clip { get; }
    public H264Format? Format { get; }

    private ClipPreview(Mp4Reader clip)
    {
        Clip = clip;
        Format = clip.Format;
        Native.NativeLibs.Ensure();
        // Not zero-copy (no window device): FFmpeg's hardware pictures are copied to system memory, VideoToolbox's are readable.
        _decoder = VideoDecoder.Create(preferHardware: true);
    }

    public static ClipPreview Open(string path)
    {
        var clip = Mp4Reader.Open(path);
        try { return new ClipPreview(clip); }
        catch { clip.Dispose(); throw; }
    }

    /// <summary>The frame showing at <paramref name="ms"/> (the last one starting at or before it).</summary>
    public int IndexAt(double ms)
    {
        var v = Clip.Video;
        int lo = 0, hi = v.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (v[mid].AtMs <= ms) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>
    /// Frame <paramref name="index"/> (dispose it when done), or null if it couldn't be decoded. Straight on from the
    /// last frame it's one decode; anywhere else it decodes from the keyframe before.
    /// </summary>
    public DecodedPicture? Frame(int index)
    {
        index = Math.Clamp(index, 0, Clip.Video.Count - 1);
        int from = index;
        if (index != _next)
        {
            while (from > 0 && !Clip.Video[from].Keyframe) from--;
            if (_decoder is H264Decoder ff) ff.Flush();
        }
        DecodedPicture? pic = null;
        for (int i = from; i <= index; i++)
        {
            var au = new AccessUnit(Clip.ReadVideo(i), (uint)(Clip.Video[i].AtMs * 90), Clip.Video[i].Keyframe, 0);
            var got = _decoder.Decode(au);
            if (got is null) continue;
            pic?.Dispose();
            pic = got;
        }
        _next = index + 1;
        return pic;
    }

    /// <summary>The first frame as RGBA, shrunk to at most <paramref name="maxWidth"/> wide (whole steps), for a thumbnail.</summary>
    public (byte[] Rgba, int Width, int Height)? Thumbnail(int maxWidth = 960)
    {
        using var pic = Frame(0);
        if (pic is null) return null;
        int step = Math.Max(1, pic.Width / maxWidth);
        return PictureToRgb.Rgba(pic, Format, step) is { } px ? (px, pic.Width / step, pic.Height / step) : null;
    }

    public void Dispose()
    {
        _decoder.Dispose();
        Clip.Dispose();
    }
}
