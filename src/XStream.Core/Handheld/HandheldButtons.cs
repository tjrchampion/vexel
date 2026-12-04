using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// A handheld's own extra buttons, which aren't part of its controller: on the ROG Ally and Ally X, the Armoury Crate
/// and Command Center buttons beside the screen. Read from the device's vendor HID interface through SDL's HIDAPI,
/// shared (Armoury Crate and Windows still see them too). Polled by the controller navigator.
/// A short press opens Vexel's menu; a long press is left alone, so the app switcher still comes up as it always has
/// (the Ally's firmware tells them apart itself: see <see cref="PressTiming"/>).
/// Only when you turn it on (Settings, or the quick menu): then <see cref="SendMakerAppAway"/> keeps Armoury Crate from
/// covering Vexel's menu after a short press.
/// The Legion Go's two Legion buttons are read the same way; the MSI Claw's (Windows) through Vexel's helper. Elsewhere the
/// Xbox button or both sticks pressed in open Vexel's menu.
/// </summary>
public sealed class HandheldButtons : IDisposable
{
    private const string Lib = "SDL2";
    private const ushort AsusVendor = 0x0B05;
    private static readonly ushort[] AllyProducts = [0x1ABE, 0x1B4C];
    /// <summary>
    /// Report 0x5A codes (as the Linux kernel's hid-asus driver names them): the ROG / Armoury Crate button's short
    /// press, Command Center, and the ROG button's long press and its release.
    /// </summary>
    internal const byte ArmouryCrate = 0x38, CommandCenter = 0xA6, ArmouryCrateHold = 0xA7, ArmouryCrateHoldEnd = 0xA8, Library = 0x93;

    [StructLayout(LayoutKind.Sequential)]
    private struct HidInfo
    {
        public IntPtr Path;
        public ushort Vendor, Product;
        public IntPtr Serial;
        public ushort Release;
        public IntPtr Manufacturer, ProductName;
        public ushort UsagePage, Usage;
        public int Interface, Class, Subclass, Protocol;
        public IntPtr Next;
    }

    [DllImport(Lib)] private static extern int SDL_hid_init();
    [DllImport(Lib)] private static extern IntPtr SDL_hid_enumerate(ushort vendor, ushort product);
    [DllImport(Lib)] private static extern void SDL_hid_free_enumeration(IntPtr devs);
    [DllImport(Lib)] private static extern IntPtr SDL_hid_open_path(IntPtr path, int exclusive);
    [DllImport(Lib)] private static extern int SDL_hid_set_nonblocking(IntPtr dev, int nonblock);
    [DllImport(Lib)] private static extern int SDL_hid_read(IntPtr dev, byte[] data, nuint length);
    [DllImport(Lib)] private static extern int SDL_hid_send_feature_report(IntPtr dev, byte[] data, nuint length);
    [DllImport(Lib)] private static extern void SDL_hid_close(IntPtr dev);

    private readonly List<IntPtr> _devices = [];
    private readonly byte[] _buf = new byte[64];
    private readonly Action<string>? _log;
    private readonly PressTiming _timing = new();
    private long _retryAt;
    private bool _broken;

    static HandheldButtons() => XStream.Core.Native.NativeLibs.Ensure();
    public HandheldButtons(Action<string>? log = null) => _log = log;

    /// <summary>Is this a handheld whose buttons Vexel reads?</summary>
    public static bool Supported(HandheldDevice? d) => (d?.Maker is HandheldMaker.Asus or HandheldMaker.Lenovo || d?.Maker == HandheldMaker.Msi && !OperatingSystem.IsLinux())
        && (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("XSTREAM_HANDHELD") is { Length: > 0 }); // a Mac pretending, for previews

    /// <summary>Raised to have the device let go and opened afresh (the setup's "Try again").</summary>
    public static int Generation { get; private set; }
    public static void Reopen() { Generation++; Reading = false; }

    /// <summary>How many of the device's interfaces are open, and whether they were greeted (for the setup's steps).</summary>
    public static int Interfaces { get; private set; }
    public static bool Greeted { get; private set; }

    /// <summary>Are the buttons being read now (the device opened)?</summary>
    public static bool Reading { get; private set; }

    /// <summary>
    /// "ASUS Tech.Inc.": the vendor interface sends its buttons only once something has greeted it. Armoury Crate's service
    /// does when Windows starts, but not always again after the controller reconnects; G-Helper and Linux send it themselves.
    /// </summary>
    internal static byte[] Greeting => AllyHid.Report([0x5A, .. "ASUS Tech.Inc."u8]);

    /// <summary>What the buttons did since the last poll: nothing, a short press (Vexel's menu) or a long one (not ours).</summary>
    public ButtonPress Poll()
    {
        if (HandheldDevice.Current is { Maker: HandheldMaker.Lenovo } legion) return PollLegion(legion.Name == "Legion Go S");
        if (HandheldDevice.Current is { Maker: HandheldMaker.Msi }) return PollClaw();
        if (_broken) return ButtonPress.None;
        try
        {
            if (_devices.Count == 0)
            {
                if (Environment.TickCount64 < _retryAt) return ButtonPress.None;
                _retryAt = Environment.TickCount64 + 1000;
                Open();
                if (_devices.Count == 0) { Reading = false; return ButtonPress.None; }
            }
            Reading = true;
            var result = ButtonPress.None;
            foreach (var dev in _devices.ToList())
            {
                for (int i = 0; i < 16; i++)
                {
                    int n = SDL_hid_read(dev, _buf, (nuint)_buf.Length);
                    if (n < 0) { SDL_hid_close(dev); _devices.Remove(dev); break; }
                    if (n == 0) break;
                    if (n >= 2 && _buf[0] == 0x5A && _buf[1] != 0) _log?.Invoke($"Handheld buttons: code {_buf[1]:X2}");
                    if (n >= 2 && _buf[0] == 0x5A) result = PressTiming.Stronger(result, _timing.Feed(_buf[1], Environment.TickCount64));
                }
            }
            return PressTiming.Stronger(result, _timing.Tick(Environment.TickCount64));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _broken = true; // SDL older than 2.0.18: no HIDAPI functions
            return ButtonPress.None;
        }
    }

    /// <summary>One input report: the ROG Ally sends 0x5A then the key's code when one of its own buttons is pressed.</summary>
    public static bool IsMenuPress(ReadOnlySpan<byte> report) =>
        report.Length >= 2 && report[0] == 0x5A && report[1] is ArmouryCrate or CommandCenter or Library;

    private VendorReader? _legion;
    private readonly TapTiming _taps = new();
    private (bool L, bool R) _legionHeld;

    /// <summary>Legion Go: the Legion L and R buttons (a tap; a hold is left alone).</summary>
    private ButtonPress PollLegion(bool goS)
    {
        _legion ??= new VendorReader(goS ? VendorHid.LegionGoS : VendorHid.LegionGo);
        Reading = _legion.Poll((r, n) => { if ((goS ? LegionReports.GoS(r.AsSpan(0, n)) : LegionReports.Go(r.AsSpan(0, n))) is { } s) _legionHeld = (s.L, s.R); });
        Greeted = Reading;
        if (!Reading) _legionHeld = default;
        long now = Environment.TickCount64;
        return PressTiming.Stronger(_taps.Feed(0, _legionHeld.L, now), _taps.Feed(1, _legionHeld.R, now));
    }

    private Task<int>? _claw;
    private long _clawNext;

    /// <summary>
    /// MSI Claw (Windows): the Claw and quick settings buttons come as Windows Management events that only an administrator
    /// may listen to, so Vexel's helper does. Asked about eight times a second.
    /// </summary>
    private ButtonPress PollClaw()
    {
        Reading = Greeted = ElevatedHelper.Running;
        if (_claw is { IsCompleted: true } done)
        {
            _claw = null;
            _clawNext = Environment.TickCount64 + 120;
            if (done.IsCompletedSuccessfully && done.Result is 41 or 88) return ButtonPress.Short;
        }
        if (_claw is null && Environment.TickCount64 >= _clawNext && ElevatedHelper.Running) _claw = ElevatedHelper.ClawButtonAsync();
        return ButtonPress.None;
    }

    /// <summary>Answering this handheld's buttons needs Vexel's helper (and so permission).</summary>
    public static bool NeedsHelper => OperatingSystem.IsWindows() && HandheldDevice.Current?.Maker == HandheldMaker.Msi;

    private static CancellationTokenSource? _sendingAway;

    /// <summary>A long press came after all: stop minimising the maker's app (its long-press screen is wanted).</summary>
    public static void StopSendingAway() => Interlocked.Exchange(ref _sendingAway, null)?.Cancel();

    private void Open()
    {
        if (SDL_hid_init() != 0) return;
        bool greeted = !OperatingSystem.IsWindows(); // Linux's driver greets it itself
        foreach (var product in AllyProducts)
        {
            var list = SDL_hid_enumerate(AsusVendor, product);
            try
            {
                for (var p = list; p != IntPtr.Zero;)
                {
                    var info = Marshal.PtrToStructure<HidInfo>(p);
                    // Windows says which collection is the vendor one; Linux (hidraw) doesn't always, so every interface is read.
                    if (info.UsagePage is 0xFF31 or 0 && SDL_hid_open_path(info.Path, 0) is var dev && dev != IntPtr.Zero)
                    {
                        SDL_hid_set_nonblocking(dev, 1);
                        if (OperatingSystem.IsWindows() && SDL_hid_send_feature_report(dev, Greeting, 64) >= 0) greeted = true;
                        _devices.Add(dev);
                    }
                    p = info.Next;
                }
            }
            finally { if (list != IntPtr.Zero) SDL_hid_free_enumeration(list); }
        }
        Interfaces = _devices.Count;
        Greeted = greeted && _devices.Count > 0;
        if (_devices.Count > 0) _log?.Invoke($"Handheld buttons: reading {_devices.Count} ROG Ally interface(s){(OperatingSystem.IsWindows() ? greeted ? ", greeted" : ", the greeting wasn't taken" : "")}");
    }

    /// <summary>
    /// Windows: for a few seconds after the button, if the maker's app (Armoury Crate, its Command Center) comes to
    /// the front, it's minimised so Vexel's menu stays on top. Nothing is closed or changed in its settings.
    /// </summary>
    public static void SendMakerAppAway(Action bringVexelBack)
    {
        if (!OperatingSystem.IsWindows()) return;
        var stop = new CancellationTokenSource();
        Interlocked.Exchange(ref _sendingAway, stop)?.Cancel();
        Task.Run(async () =>
        {
            var until = Environment.TickCount64 + 6000; // Armoury Crate not open yet takes a while to come up
            while (Environment.TickCount64 < until && !stop.IsCancellationRequested)
            {
                await Task.Delay(100);
                try
                {
                    var fg = GetForegroundWindow();
                    if (fg == IntPtr.Zero || !BelongsToMaker(fg) || stop.IsCancellationRequested) continue;
                    ShowWindow(fg, 6); // minimise
                    bringVexelBack();
                }
                catch { /* gone, or not ours to look at */ }
            }
        });
    }

    /// <summary>Is this window the maker's app? A Store app's window belongs to ApplicationFrameHost, with the app's own inside it.</summary>
    private static bool BelongsToMaker(IntPtr window)
    {
        string Owner(IntPtr w)
        {
            if (GetWindowThreadProcessId(w, out uint pid) == 0) return "";
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        string name = Owner(window);
        if (IsMakerApp(name)) return true;
        if (name != "ApplicationFrameHost") return false;
        var inner = FindWindowExW(window, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
        return inner != IntPtr.Zero && IsMakerApp(Owner(inner));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string cls, string? title);

    /// <summary>The maker's button app: ASUS Armoury Crate (and its SE and Command Center parts). Public for tests.</summary>
    public static bool IsMakerApp(string process) =>
        process.StartsWith("ArmouryCrate", StringComparison.OrdinalIgnoreCase) || process.StartsWith("LegionSpace", StringComparison.OrdinalIgnoreCase) || process.StartsWith("LegionGoQuickSettings", StringComparison.OrdinalIgnoreCase)
        || process.StartsWith("MSI Center", StringComparison.OrdinalIgnoreCase) || process.StartsWith("MSI_Center", StringComparison.OrdinalIgnoreCase) || process.Equals("CommandCenter", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    public void Dispose()
    {
        Reading = false;
        Interfaces = 0;
        foreach (var d in _devices) try { SDL_hid_close(d); } catch { }
        _devices.Clear();
        _legion?.Dispose();
    }
}

public enum ButtonPress { None, Short, Long }

/// <summary>
/// Tells a short press of a handheld button from a long one. The ROG Ally's firmware does the timing: the ROG button
/// sends 0x38 for a short press and 0xA7 when it's held (0xA8 when let go). A 0x38 waits <see cref="ShortWaitMs"/> in
/// case a hold follows it (firmware that sends both), so a hold never opens Vexel's menu. Command Center has no hold
/// code of its own (held for three seconds, Windows shows its Ctrl+Alt+Delete screen, which covers everything anyway).
/// Public for tests.
/// </summary>
public sealed class PressTiming
{
    public const int ShortWaitMs = 300;
    /// <summary>A button let go this long after it went down was held (firmware that sends no hold code of its own).</summary>
    public const int HeldMs = 600, HeldMaxMs = 3000;
    private long? _shortAt, _downAt;

    /// <summary>One button code from a report, at <paramref name="now"/> (ms).</summary>
    public ButtonPress Feed(byte code, long now)
    {
        switch (code)
        {
            case HandheldButtons.CommandCenter or HandheldButtons.Library: _downAt = null; return ButtonPress.Short;
            case HandheldButtons.ArmouryCrate: _shortAt ??= now; if (_downAt is not { } d || now - d > HeldMaxMs) _downAt = now; return ButtonPress.None;
            case HandheldButtons.ArmouryCrateHold: _shortAt = _downAt = null; return ButtonPress.Long;
            case 0: // let go
                long held = now - (_downAt ?? now);
                _downAt = null;
                return held is >= HeldMs and <= HeldMaxMs ? ButtonPress.Long : ButtonPress.None;
            default: return ButtonPress.None;
        }
    }

    /// <summary>A short press is let through once nothing has followed it for <see cref="ShortWaitMs"/>.</summary>
    public ButtonPress Tick(long now)
    {
        if (_shortAt is not { } at || now - at < ShortWaitMs) return ButtonPress.None;
        _shortAt = null;
        return ButtonPress.Short;
    }

    /// <summary>A long press wins over a short one seen in the same poll.</summary>
    public static ButtonPress Stronger(ButtonPress a, ButtonPress b) => (ButtonPress)Math.Max((int)a, (int)b);
}
