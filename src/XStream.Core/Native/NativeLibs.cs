using System.Reflection;
using System.Runtime.InteropServices;

namespace XStream.Core.Native;

/// <summary>
/// Finds the native libraries XStream uses (SDL2 for controllers and the video window, FFmpeg for
/// decoding) in the usual places on macOS (Homebrew), Windows (next to the app) and Linux (next to the app in the
/// AppImage, then the system's own folders). Override with XSTREAM_SDL2 (file) and XSTREAM_FFMPEG (folder).
/// </summary>
public static class NativeLibs
{
    private static int _registered;

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1) return;
        NativeLibrary.SetDllImportResolver(typeof(NativeLibs).Assembly, Resolve);
    }

    private static readonly List<string> SearchDirs =
    [
        AppContext.BaseDirectory, "/opt/homebrew/lib", "/usr/local/lib", "/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib",
    ];

    /// <summary>
    /// Search <paramref name="dir"/> first (the single-file Windows build unpacks SDL2/FFmpeg there).
    /// Call before the first native call.
    /// </summary>
    public static void AddSearchDirectory(string dir)
    {
        lock (SearchDirs) if (!SearchDirs.Contains(dir)) SearchDirs.Insert(0, dir);
    }

    private static string[] Dirs() { lock (SearchDirs) return SearchDirs.ToArray(); }

    /// <summary>The folders searched, first first (other bundled programs, like the PlayStation helper, are looked for there too).</summary>
    public static IReadOnlyList<string> SearchDirectories => Dirs();

    /// <summary>True if the library can be found and loaded (for the launcher's system check).</summary>
    public static bool CanLoad(string name) => name switch
    {
        "SDL2" => Sdl2(typeof(NativeLibs).Assembly, null) != IntPtr.Zero,
        _ => FFmpeg(name) != IntPtr.Zero,
    };

    private static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        return name switch
        {
            "SDL2" => Sdl2(asm, path),
            "avcodec" or "avutil" => FFmpeg(name),
            "opus" => Opus(),
            "vexel-sqlite" => Local.Sqlite.Resolve(name),
            _ => IntPtr.Zero,
        };
    }

    private static IntPtr Sdl2(Assembly asm, DllImportSearchPath? path)
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("XSTREAM_SDL2") is { Length: > 0 } env) candidates.Add(env);
        candidates.AddRange(new[] { "SDL2", "SDL2.dll", "libSDL2.dylib", "libSDL2-2.0.0.dylib", "libSDL2-2.0.so.0", "libSDL2.so" });
        foreach (var d in Dirs())
            candidates.AddRange(new[] { Path.Combine(d, "libSDL2.dylib"), Path.Combine(d, "SDL2.dll"), Path.Combine(d, "libSDL2-2.0.so.0") });
        foreach (var c in candidates)
            if (NativeLibrary.TryLoad(c, asm, path, out var h) || NativeLibrary.TryLoad(c, out h)) return h;
        return IntPtr.Zero;
    }

    /// <summary>libopus (optional: audio falls back to the managed Concentus decoder without it).</summary>
    private static IntPtr Opus()
    {
        if (Environment.GetEnvironmentVariable("XSTREAM_OPUS") is "managed") return IntPtr.Zero;
        string[] names = ["opus.dll", "libopus-0.dll", "libopus.dylib", "libopus.0.dylib", "libopus.so.0", "libopus.so"];
        foreach (var d in Dirs())
            foreach (var n in names)
            {
                var f = Path.Combine(d, n);
                if (File.Exists(f) && NativeLibrary.TryLoad(f, out var h)) return h;
            }
        foreach (var n in names) if (NativeLibrary.TryLoad(n, out var h)) return h;
        return IntPtr.Zero;
    }

    /// <summary>FFmpeg libraries carry their major version in the file name (avcodec-61.dll, libavcodec.so.61 ...).</summary>
    private static IntPtr FFmpeg(string lib)
    {
        var dirs = new List<string>();
        if (Environment.GetEnvironmentVariable("XSTREAM_FFMPEG") is { Length: > 0 } env) dirs.Add(env);
        dirs.AddRange(Dirs());
        if (OperatingSystem.IsLinux()) EnsureLibva(dirs);
        dirs.Add("/opt/homebrew/opt/ffmpeg/lib");
        foreach (var d in dirs.Where(Directory.Exists))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(d); } catch { continue; }
            foreach (var f in files.OrderByDescending(f => f, StringComparer.Ordinal))
            {
                var n = Path.GetFileName(f);
                bool match = n.StartsWith(lib + "-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                          || n.StartsWith("lib" + lib, StringComparison.Ordinal) && (n.Contains(".so") || n.EndsWith(".dylib"));
                if (match && NativeLibrary.TryLoad(f, out var h)) return h;
            }
        }
        foreach (var c in new[] { lib, "lib" + lib })
            if (NativeLibrary.TryLoad(c, out var h)) return h;
        return IntPtr.Zero;
    }

    [DllImport("libc.so.6", EntryPoint = "setenv")] private static extern int SetEnv(string name, string value, int overwrite);
    private static int _libva;

    /// <summary>
    /// Linux: the AppImage's FFmpeg is built with VA-API (hardware decoding on the Steam Deck and other AMD / Intel
    /// machines), so it needs libva. The system's own copy goes first: it matches the system's GPU drivers. A spare
    /// copy ships in the "fallback" folder next to the AppImage's FFmpeg for systems without one, and is only loaded
    /// then (decoding is in software there anyway, as there's no VA-API driver either). Loading it first means FFmpeg
    /// uses it.
    /// </summary>
    private static void EnsureLibva(IEnumerable<string> ffmpegDirs)
    {
        if (Interlocked.Exchange(ref _libva, 1) == 1) return;
        if (NativeLibrary.TryLoad("libva.so.2", out _)) return;
        string? spare = ffmpegDirs.Select(d => Path.Combine(d, "fallback")).FirstOrDefault(d => File.Exists(Path.Combine(d, "libva.so.2")));
        if (spare is null) return;
        try
        {
            // The spare copy looks for GPU drivers where Ubuntu keeps them; point it at the other usual places too.
            SetEnv("LIBVA_DRIVERS_PATH", "/usr/lib/dri:/usr/lib64/dri:/usr/lib/x86_64-linux-gnu/dri", 0);
        }
        catch { }
        foreach (var n in new[] { "libva.so.2", "libva-drm.so.2" })
            NativeLibrary.TryLoad(Path.Combine(spare, n), out _);
    }
}
