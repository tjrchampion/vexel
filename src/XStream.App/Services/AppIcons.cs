using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using XStream.Core.Local;

namespace XStream.App.Services;

/// <summary>An app's icon as a picture on disk: what its list gives (Mac, Linux), or Windows' own large icon for its shortcut or program.</summary>
public static unsafe class AppIcons
{
    public static string? For(InstalledGame app, string cache)
    {
        if (AppCatalog.IconFor(app, cache) is { } there && File.Exists(there)) return there;
        if (!OperatingSystem.IsWindows() || app.Launch.File is not { Length: > 0 } file || !File.Exists(file)) return null;
        string png = Path.Combine(cache, "icon-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(file.ToLowerInvariant())), 0, 8) + ".png");
        if (File.Exists(png)) return png;
        try { return Windows(file, png) ? png : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static bool Windows(string file, string png)
    {
        const int size = 256;
        int init = CoInitializeEx(IntPtr.Zero, 0);
        var iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"); // IShellItemImageFactory
        IntPtr item = IntPtr.Zero, bitmap = IntPtr.Zero, dc = IntPtr.Zero;
        try
        {
            if (SHCreateItemFromParsingName(file, IntPtr.Zero, in iid, out item) < 0 || item == IntPtr.Zero) return false;
            // GetImage(SIZE, ICONONLY | BIGGERSIZEOK, HBITMAP*)
            var get = (delegate* unmanaged[Stdcall]<IntPtr, long, int, IntPtr*, int>)((IntPtr*)*(IntPtr*)item)[3];
            if (get(item, size | ((long)size << 32), 0x4 | 0x1, &bitmap) < 0 || bitmap == IntPtr.Zero) return false;
            dc = GetDC(IntPtr.Zero);
            int* head = stackalloc int[11]; // BITMAPINFOHEADER and a colour
            new Span<int>(head, 11).Clear();
            head[0] = 40;
            if (GetDIBits(dc, bitmap, 0, 0, null, head, 0) == 0) return false;
            int w = head[1], h = Math.Abs(head[2]);
            if (w is < 16 or > 1024 || h is < 16 or > 1024) return false;
            new Span<int>(head, 11).Clear();
            head[0] = 40; head[1] = w; head[2] = -h; head[3] = 1 | (32 << 16); // top row first, 32 bits
            byte[] px = new byte[w * h * 4];
            fixed (byte* p = px)
            {
                if (GetDIBits(dc, bitmap, 0, (uint)h, p, head, 0) != h) return false;
                bool alpha = false;
                for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { alpha = true; break; }
                if (!alpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255; // an old icon without any
                Directory.CreateDirectory(Path.GetDirectoryName(png)!);
                using var b = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, (IntPtr)p, new PixelSize(w, h), new Vector(96, 96), w * 4);
                b.Save(png);
            }
            return true;
        }
        finally
        {
            if (dc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (item != IntPtr.Zero) Marshal.Release(item);
            if (init >= 0) CoUninitialize();
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string path, IntPtr ctx, in Guid iid, out IntPtr item);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr r, int apartment);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr w);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr w, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte* bits, int* info, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
}
