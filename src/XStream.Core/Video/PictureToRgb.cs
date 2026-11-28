namespace XStream.Core.Video;

/// <summary>
/// A decoded picture (in system memory) to 8-bit BGRA or RGBA, on the CPU: for clip thumbnails and the Clips page's
/// preview, not the stream (the renderers do that on the GPU). Can shrink by a whole factor as it goes.
/// </summary>
public static unsafe class PictureToRgb
{
    /// <summary>
    /// Converts <paramref name="pic"/> to <paramref name="width"/> x <paramref name="height"/> pixels (every
    /// <paramref name="step"/>th pixel), into <paramref name="dest"/> with rows <paramref name="destStride"/> bytes apart.
    /// False for pictures still on the GPU.
    /// </summary>
    public static bool Convert(DecodedPicture pic, H264Format? format, int step, byte* dest, int destStride, bool bgra, out int width, out int height)
    {
        step = Math.Max(1, step);
        width = pic.Width / step; height = pic.Height / step;
        if (pic.Layout is not (PlaneLayout.Nv12 or PlaneLayout.Yuv420p)) return false;
        bool full = format?.FullRange ?? false, bt601 = format?.Bt601 ?? false;
        // Y'CbCr to R'G'B' (BT.709 or BT.601), in 16.16 fixed point.
        double kr = bt601 ? 0.299 : 0.2126, kb = bt601 ? 0.114 : 0.0722, kg = 1 - kr - kb;
        double ys = full ? 1 : 255.0 / 219, cs = full ? 1 : 255.0 / 224;
        int yOff = full ? 0 : 16;
        int cy = (int)(ys * 65536), crR = (int)(2 * (1 - kr) * cs * 65536), cbB = (int)(2 * (1 - kb) * cs * 65536);
        int cbG = (int)(2 * (1 - kb) * kb / kg * cs * 65536), crG = (int)(2 * (1 - kr) * kr / kg * cs * 65536);
        byte* yp = pic.Plane(0), up = pic.Plane(1), vp = pic.Layout == PlaneLayout.Yuv420p ? pic.Plane(2) : null;
        int ys0 = pic.Pitch(0), us = pic.Pitch(1), vs = pic.Layout == PlaneLayout.Yuv420p ? pic.Pitch(2) : 0;
        int ri = bgra ? 2 : 0, bi = bgra ? 0 : 2;
        for (int row = 0; row < height; row++)
        {
            int sy = row * step;
            byte* yr = yp + (long)sy * ys0, ur = up + (long)(sy / 2) * us, vr = vp is null ? null : vp + (long)(sy / 2) * vs;
            byte* o = dest + (long)row * destStride;
            for (int col = 0; col < width; col++)
            {
                int sx = col * step;
                int y = (yr[sx] - yOff) * cy;
                int cb, cr;
                if (vr is null) { cb = ur[sx & ~1] - 128; cr = ur[(sx & ~1) + 1] - 128; }
                else { cb = ur[sx / 2] - 128; cr = vr[sx / 2] - 128; }
                o[ri] = Clamp((y + crR * cr) >> 16);
                o[1] = Clamp((y - cbG * cb - crG * cr) >> 16);
                o[bi] = Clamp((y + cbB * cb) >> 16);
                o[3] = 255;
                o += 4;
            }
        }
        return true;
    }

    /// <summary>As <see cref="Convert(DecodedPicture, H264Format?, int, byte*, int, bool, out int, out int)"/>, into memory at <paramref name="dest"/> (a locked bitmap).</summary>
    public static bool Convert(DecodedPicture pic, H264Format? format, int step, IntPtr dest, int destStride, bool bgra) =>
        Convert(pic, format, step, (byte*)dest, destStride, bgra, out _, out _);

    /// <summary>The whole picture as tightly packed RGBA (null if it's on the GPU).</summary>
    public static byte[]? Rgba(DecodedPicture pic, H264Format? format, int step = 1)
    {
        step = Math.Max(1, step);
        var px = new byte[(pic.Width / step) * (pic.Height / step) * 4];
        fixed (byte* p = px)
            return Convert(pic, format, step, p, (pic.Width / step) * 4, bgra: false, out _, out _) ? px : null;
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
}
