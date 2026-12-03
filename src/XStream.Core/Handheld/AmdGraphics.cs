using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// AMD's driver settings, the ones Armoury Crate's Command Center and AMD Software show: AMD Fluid Motion Frames (frame
/// generation), Radeon Super Resolution (upscaling) and the frame rate limit (Frame Rate Target Control, or Radeon
/// Chill where that's gone). Through AMD's ADLX library (amdadlx64.dll), which AMD's Windows driver installs: Windows
/// with AMD graphics only. They're the driver's global settings; Vexel's per-game profiles switch them as games start
/// and end. Called through ADLX's C function tables (layouts from AMD's ADLX SDK headers) with no extra files.
/// </summary>
public sealed unsafe class AmdGraphics
{
    private static readonly object Gate = new();
    private static AmdGraphics? _instance;
    private static bool _tried;
    private readonly IntPtr _system; // IADLXSystem* (not reference-counted)
    private readonly IntPtr _gpu;    // IADLXGPU* of the first AMD GPU (kept for Vexel's lifetime)

    private AmdGraphics(IntPtr system, IntPtr gpu) { _system = system; _gpu = gpu; }

    /// <summary>AMD's settings on this computer (null: not Windows, no AMD driver, or a driver too old for ADLX).</summary>
    public static AmdGraphics? Open(Action<string>? log = null)
    {
        lock (Gate)
        {
            if (_tried) return _instance;
            _tried = true;
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return null;
            try
            {
                if (!NativeLibrary.TryLoad("amdadlx64.dll", out var lib)) return null;
                if (!NativeLibrary.TryGetExport(lib, "ADLXQueryFullVersion", out var query) ||
                    !NativeLibrary.TryGetExport(lib, "ADLXInitialize", out var init)) return null;
                ulong version;
                if (((delegate* unmanaged[Cdecl]<ulong*, int>)query)(&version) != 0) return null;
                IntPtr system;
                // The driver's own version: Vexel only uses what every ADLX driver has had since 1.0-1.2.
                int r = ((delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)init)(version, &system);
                if (r is not (0 or 2) && NativeLibrary.TryGetExport(lib, "ADLXInitializeWithIncompatibleDriver", out var legacy))
                    r = ((delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)legacy)(version, &system);
                if (r is not (0 or 2) || system == 0) { log?.Invoke($"AMD ADLX: couldn't start ({r})"); return null; }
                // IADLXSystem.GetGPUs (slot 1), then the list's At_GPUList (slot 11) for the first one.
                IntPtr list;
                if (Call(system, 1, &list) != 0 || list == 0) return null;
                IntPtr gpu = 0;
                uint size = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(list, 3))(list);
                if (size > 0) ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(list, 11))(list, 0, &gpu);
                Release(list);
                if (gpu == 0) return null;
                log?.Invoke($"AMD ADLX {version >> 48}.{(version >> 32) & 0xFFFF}: {size} GPU(s)");
                return _instance = new AmdGraphics(system, gpu);
            }
            catch (Exception e) { log?.Invoke("AMD ADLX: " + e.Message); return null; }
        }
    }

    private static IntPtr Slot(IntPtr obj, int i) => (*(IntPtr**)obj)[i];
    private static int Call(IntPtr obj, int slot, IntPtr* result) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(obj, slot))(obj, result);
    private static int CallGpu(IntPtr obj, int slot, IntPtr gpu, IntPtr* result) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Slot(obj, slot))(obj, gpu, result);
    private static void Release(IntPtr obj) { if (obj != 0) ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(obj, 1))(obj); }
    private static bool Bool(IntPtr obj, int slot) { byte b = 0; return ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(obj, slot))(obj, &b) == 0 && b != 0; }
    private static int SetBool(IntPtr obj, int slot, bool on) => ((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)Slot(obj, slot))(obj, on ? (byte)1 : (byte)0);
    private static int SetInt(IntPtr obj, int slot, int v) => ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(obj, slot))(obj, v);
    private static int GetInt(IntPtr obj, int slot) { int v = 0; ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(obj, slot))(obj, &v); return v; }
    private static (int Min, int Max) Range(IntPtr obj, int slot) { int* r = stackalloc int[3]; ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(obj, slot))(obj, r); return (r[0], r[1]); }

    /// <summary>The frame rate of the game in front, and the graphics chip's load, temperature and power, from the driver.</summary>
    public (int? Fps, int? Usage, int? Temp, double? Watts) Metrics()
    {
        lock (Gate)
        {
            IntPtr services = 0, fps = 0, gpu = 0;
            try
            {
                if (Call(_system, 9, &services) != 0 || services == 0) return default; // GetPerformanceMonitoringServices
                // IADLXPerformanceMonitoringServices: GetCurrentGPUMetrics 18, GetCurrentFPS 20. Their values start after TimeStamp (3).
                int? rate = null;
                if (Call(services, 20, &fps) == 0 && fps != 0) { int v = 0; if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(fps, 4))(fps, &v) == 0 && v > 0) rate = v; }
                if (CallGpu(services, 18, _gpu, &gpu) != 0 || gpu == 0) return (rate, null, null, null);
                double? usage = Number(gpu, 4), temp = Number(gpu, 7) ?? Number(gpu, 8), watts = Number(gpu, 9) ?? Number(gpu, 10);
                return (rate, usage is { } u ? (int)Math.Round(u) : null, temp is { } t ? (int)Math.Round(t) : null, watts);
            }
            catch { return default; }
            finally { Release(gpu); Release(fps); Release(services); }
        }
    }

    private static double? Number(IntPtr obj, int slot) { double d = 0; return ((delegate* unmanaged[Stdcall]<IntPtr, double*, int>)Slot(obj, slot))(obj, &d) == 0 && d > 0 ? d : null; }

    /// <summary>Runs <paramref name="use"/> with one of the 3D settings, released afterwards.</summary>
    private T With3D<T>(Func<IntPtr, IntPtr> get, Func<IntPtr, T> use, T fallback)
    {
        lock (Gate)
        {
            IntPtr services = 0, setting = 0;
            try
            {
                if (Call(_system, 7, &services) != 0 || services == 0) return fallback; // Get3DSettingsServices
                setting = get(services);
                return setting == 0 ? fallback : use(setting);
            }
            catch { return fallback; }
            finally { Release(setting); Release(services); }
        }
    }

    // IADLX3DSettingsServices: GetChill 4 (gpu), GetFrameRateTargetControl 9 (gpu), GetRadeonSuperResolution 14.
    // IADLX3DSettingsServices1 (QueryInterface L"IADLX3DSettingsServices1"): GetAMDFluidMotionFrames 17.
    private IntPtr GetRsr(IntPtr s) { IntPtr p; return Call(s, 14, &p) == 0 ? p : 0; }
    private IntPtr GetFrtc(IntPtr s) { IntPtr p; return CallGpu(s, 9, _gpu, &p) == 0 ? p : 0; }
    private IntPtr GetChill(IntPtr s) { IntPtr p; return CallGpu(s, 4, _gpu, &p) == 0 ? p : 0; }
    private static IntPtr GetAfmf(IntPtr s)
    {
        IntPtr s1 = 0, p = 0;
        fixed (char* iid = "IADLX3DSettingsServices1")
            if (((delegate* unmanaged[Stdcall]<IntPtr, char*, IntPtr*, int>)Slot(s, 2))(s, iid, &s1) != 0 || s1 == 0) return 0;
        try { return Call(s1, 17, &p) == 0 ? p : 0; } finally { Release(s1); }
    }

    // Each setting: IsSupported 3, IsEnabled 4, then its own.
    public bool HasFrameGeneration => With3D(GetAfmf, f => Bool(f, 3), false);
    public bool FrameGeneration => With3D(GetAfmf, f => Bool(f, 4), false);
    public string? SetFrameGeneration(bool on) => With3D(GetAfmf, f => Result(SetBool(f, 5, on), "Fluid Motion Frames"), "This driver has no Fluid Motion Frames");

    public bool HasSuperResolution => With3D(GetRsr, r => Bool(r, 3), false);
    public bool SuperResolution => With3D(GetRsr, r => Bool(r, 4), false);
    public string? SetSuperResolution(bool on) => With3D(GetRsr, r => Result(SetBool(r, 5, on), "Radeon Super Resolution"), "This driver has no Radeon Super Resolution");

    /// <summary>The frame rate limit: Frame Rate Target Control where the driver still has it, else Radeon Chill (min = max).</summary>
    public bool HasFrameLimit => With3D(GetFrtc, f => Bool(f, 3), false) || With3D(GetChill, c => Bool(c, 3), false);

    /// <summary>The limit now (null: off).</summary>
    public int? FrameLimit
    {
        get
        {
            // FRTC: IsEnabled 4, GetFPS 6. Chill: IsEnabled 4, GetMaxFPS 7.
            int? frtc = With3D(GetFrtc, f => Bool(f, 3) ? Bool(f, 4) ? GetInt(f, 6) : 0 : (int?)null, null);
            if (frtc is { } x) return x > 0 ? x : null;
            return With3D(GetChill, c => Bool(c, 3) && Bool(c, 4) ? GetInt(c, 7) : (int?)null, null);
        }
    }

    /// <summary>Limits games to <paramref name="fps"/> frames a second (null: no limit).</summary>
    public string? SetFrameLimit(int? fps)
    {
        // FRTC: GetFPSRange 5, SetEnabled 7, SetFPS 8.
        var frtc = With3D(GetFrtc, f =>
        {
            if (!Bool(f, 3)) return "unsupported";
            if (fps is { } v)
            {
                var (min, max) = Range(f, 5);
                if (SetInt(f, 8, Math.Clamp(v, min, max)) is var r1 and not 0) return Result(r1, "the frame rate limit");
            }
            return Result(SetBool(f, 7, fps is not null), "the frame rate limit");
        }, "unsupported");
        if (frtc != "unsupported") return frtc;
        // Chill: GetFPSRange 5, SetEnabled 8, SetMinFPS 9, SetMaxFPS 10.
        return With3D(GetChill, c =>
        {
            if (!Bool(c, 3)) return "This driver has no frame rate limit";
            if (fps is { } v)
            {
                var (min, max) = Range(c, 5);
                int x = Math.Clamp(v, min, max);
                SetInt(c, 10, x);
                SetInt(c, 9, x);
            }
            return Result(SetBool(c, 8, fps is not null), "the frame rate limit");
        }, "This driver has no frame rate limit");
    }

    private static string? Result(int r, string what) => r is 0 or 1 ? null : $"AMD's driver refused {what} ({r})"; // 1: already set
}
