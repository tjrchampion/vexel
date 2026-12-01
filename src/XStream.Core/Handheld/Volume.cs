using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>The speakers' volume (0-100) and the microphone's mute, for the quick menu.</summary>
public interface IVolume
{
    string Method { get; }
    int? Get();
    string? Set(int percent);
    bool? MicMuted();
    string? SetMicMuted(bool muted);
}

public static class Volume
{
    /// <summary>This computer's volume control (null: none found).</summary>
    public static IVolume? ForThisComputer()
    {
        if (OperatingSystem.IsWindows()) return new WindowsVolume();
        if (OperatingSystem.IsMacOS()) return new MacVolume();
        if (OperatingSystem.IsLinux())
        {
            if (HostShell.Run("wpctl", ["get-volume", "@DEFAULT_AUDIO_SINK@"], 3000) is { Code: 0 }) return new WpctlVolume();
            if (HostShell.Run("pactl", ["get-sink-volume", "@DEFAULT_SINK@"], 3000) is { Code: 0 }) return new PactlVolume();
        }
        return null;
    }

    /// <summary>"Volume: 0.45 [MUTED]" (wpctl) → 45. Public for tests.</summary>
    public static int? ParseWpctl(string? s)
    {
        if (s is null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(s, @"Volume:\s*([0-9.]+)");
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            ? (int)Math.Round(Math.Clamp(v, 0, 1.5) * 100) : null;
    }

    /// <summary>"Volume: front-left: 29491 /  45% / ..." (pactl) → 45. Public for tests.</summary>
    public static int? ParsePactl(string? s)
    {
        if (s is null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(s, @"(\d+)%");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }
}

/// <summary>
/// Windows: the default speakers and microphone through Core Audio (IAudioEndpointVolume), called through the COM
/// interfaces' function tables directly, so it works in the trimmed single-file build.
/// </summary>
internal sealed unsafe class WindowsVolume : IVolume
{
    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public string Method => "Windows audio";

    public int? Get() => With(0, v =>
    {
        float level;
        return ((delegate* unmanaged[Stdcall]<IntPtr, float*, int>)Slot(v, 9))(v, &level) == 0 ? (int)Math.Round(level * 100) : (int?)null;
    }, null);

    public string? Set(int percent) => With(0, v =>
    {
        var empty = Guid.Empty;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, float, Guid*, int>)Slot(v, 7))(v, Math.Clamp(percent, 0, 100) / 100f, &empty);
        return hr == 0 ? null : $"Windows refused the volume (0x{hr:X8})";
    }, "No speakers");

    public bool? MicMuted() => With(1, v =>
    {
        int muted;
        return ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(v, 15))(v, &muted) == 0 ? muted != 0 : (bool?)null;
    }, null);

    public string? SetMicMuted(bool muted) => With(1, v =>
    {
        var empty = Guid.Empty;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, int>)Slot(v, 14))(v, muted ? 1 : 0, &empty);
        return hr == 0 ? null : $"Windows refused (0x{hr:X8})";
    }, "No microphone");

    // IAudioEndpointVolume (after IUnknown's 3): ...SetMasterVolumeLevelScalar 7, GetMasterVolumeLevelScalar 9, SetMute 14, GetMute 15.
    private static IntPtr Slot(IntPtr obj, int i) => (*(IntPtr**)obj)[i];

    /// <summary>The default device's volume control (0 speakers, 1 microphone), released afterwards.</summary>
    private static T With<T>(int flow, Func<IntPtr, T> use, T fallback)
    {
        if (!OperatingSystem.IsWindows()) return fallback;
        IntPtr enumerator = 0, device = 0, volume = 0;
        bool init = CoInitializeEx(0, 0x2) >= 0; // apartment-threaded; S_FALSE if already
        try
        {
            var clsid = ClsidEnumerator; var iid = IidEnumerator;
            if (CoCreateInstance(&clsid, 0, 0x17, &iid, &enumerator) != 0) return fallback;
            // IMMDeviceEnumerator.GetDefaultAudioEndpoint (slot 4): flow, role eMultimedia (1).
            if (((delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)Slot(enumerator, 4))(enumerator, flow, 1, &device) != 0) return fallback;
            // IMMDevice.Activate (slot 3).
            var iidVol = IidEndpointVolume;
            if (((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int, IntPtr, IntPtr*, int>)Slot(device, 3))(device, &iidVol, 0x17, 0, &volume) != 0) return fallback;
            return use(volume);
        }
        catch { return fallback; }
        finally
        {
            foreach (var p in new[] { volume, device, enumerator })
                if (p != 0) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(p, 2))(p);
            if (init) CoUninitialize();
        }
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, IntPtr outer, uint context, Guid* iid, IntPtr* obj);
}

/// <summary>Mac: AppleScript's volume settings. The microphone is "muted" by its input volume going to 0 (and back).</summary>
internal sealed class MacVolume : IVolume
{
    private static int _micBefore = 75;
    public string Method => "macOS";
    private static string? Script(string s) => HostShell.Run("osascript", ["-e", s], 4000) is { Code: 0 } r ? r.Output.Trim() : null;
    public int? Get() => int.TryParse(Script("output volume of (get volume settings)"), out int v) ? v : null;
    public string? Set(int percent) => Script($"set volume output volume {Math.Clamp(percent, 0, 100)}") is null ? "macOS refused the volume" : null;
    public bool? MicMuted() => int.TryParse(Script("input volume of (get volume settings)"), out int v) ? v == 0 : null;
    public string? SetMicMuted(bool muted)
    {
        if (muted && int.TryParse(Script("input volume of (get volume settings)"), out int now) && now > 0) _micBefore = now;
        return Script($"set volume input volume {(muted ? 0 : _micBefore)}") is null ? "macOS refused" : null;
    }
}

/// <summary>Linux with PipeWire: wpctl.</summary>
internal sealed class WpctlVolume : IVolume
{
    public string Method => "PipeWire";
    public int? Get() => Volume.ParseWpctl(HostShell.Run("wpctl", ["get-volume", "@DEFAULT_AUDIO_SINK@"], 3000)?.Output);
    public string? Set(int percent) => HostShell.Run("wpctl", ["set-volume", "@DEFAULT_AUDIO_SINK@", (Math.Clamp(percent, 0, 100) / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)], 3000) is { Code: 0 } ? null : "wpctl failed";
    public bool? MicMuted() => HostShell.Run("wpctl", ["get-volume", "@DEFAULT_AUDIO_SOURCE@"], 3000) is { Code: 0 } r ? r.Output.Contains("MUTED") : null;
    public string? SetMicMuted(bool muted) => HostShell.Run("wpctl", ["set-mute", "@DEFAULT_AUDIO_SOURCE@", muted ? "1" : "0"], 3000) is { Code: 0 } ? null : "wpctl failed";
}

/// <summary>Linux with PulseAudio (or PipeWire's Pulse side, without wpctl): pactl.</summary>
internal sealed class PactlVolume : IVolume
{
    public string Method => "PulseAudio";
    public int? Get() => Volume.ParsePactl(HostShell.Run("pactl", ["get-sink-volume", "@DEFAULT_SINK@"], 3000)?.Output);
    public string? Set(int percent) => HostShell.Run("pactl", ["set-sink-volume", "@DEFAULT_SINK@", $"{Math.Clamp(percent, 0, 100)}%"], 3000) is { Code: 0 } ? null : "pactl failed";
    public bool? MicMuted() => HostShell.Run("pactl", ["get-source-mute", "@DEFAULT_SOURCE@"], 3000) is { Code: 0 } r ? r.Output.Contains("yes") : null;
    public string? SetMicMuted(bool muted) => HostShell.Run("pactl", ["set-source-mute", "@DEFAULT_SOURCE@", muted ? "1" : "0"], 3000) is { Code: 0 } ? null : "pactl failed";
}
