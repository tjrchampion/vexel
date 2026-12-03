using System.Runtime.InteropServices;
using System.Text;
using XStream.Core.Xbox;

namespace XStream.Core.Input;

/// <summary>A pretend Xbox 360 controller that games on this computer see.</summary>
public interface IVirtualPad : IDisposable
{
    void Send(in GamepadState s);
    /// <summary>The game's rumble (large, small motor, 0..1).</summary>
    Action<float, float>? Rumble { get; set; }
    /// <summary>The XInput slot it took (Windows; -1: not known).</summary>
    int Slot { get; }
}

/// <summary>
/// Windows: the ViGEmBus driver's virtual Xbox 360 controller, spoken to directly (the calls its own client library makes).
/// Only when you've installed that driver; Vexel never installs one.
/// </summary>
public sealed unsafe class ViGEmPad : IVirtualPad
{
    private static readonly Guid Bus = new(0x96E42B22, 0xF5E9, 0x42F8, 0xB0, 0x43, 0xED, 0x0F, 0x93, 0x2F, 0x01, 0x4F);
    /// <summary>CTL_CODE(0x2A, 0x801 + n, METHOD_BUFFERED, access). Public for tests.</summary>
    public static uint Code(uint n, uint access) => (0x2Au << 16) | (access << 14) | ((0x801 + n) << 2);
    private const uint Write = 2, ReadWrite = 3;

    private readonly IntPtr _bus;
    private readonly uint _serial;
    private volatile bool _closing;
    public Action<float, float>? Rumble { get; set; }
    public int Slot { get; } = -1;

    public static bool Installed => OperatingSystem.IsWindows() && Path() is not null;

    public ViGEmPad()
    {
        string path = Path() ?? throw new InvalidOperationException("ViGEmBus isn't installed");
        _bus = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000080 | 0x20000000 | 0x80000000, IntPtr.Zero);
        if (_bus == -1) throw new InvalidOperationException("ViGEmBus can't be opened");
        try
        {
            uint* version = stackalloc uint[] { 8, 1 };
            if (!Io(Code(2, Write), version, 8)) throw new InvalidOperationException("This ViGEmBus is too old");
            for (uint serial = 1; serial <= 16 && _serial == 0; serial++)
            {
                byte* plug = stackalloc byte[16];
                *(uint*)plug = 16; *(uint*)(plug + 4) = serial; *(uint*)(plug + 8) = 0; // Xbox 360 wired
                *(ushort*)(plug + 12) = 0x045E; *(ushort*)(plug + 14) = 0x028E;
                if (Io(Code(0, Write), plug, 16)) _serial = serial;
            }
            if (_serial == 0) throw new InvalidOperationException("ViGEmBus has no room for another controller");
            uint* ready = stackalloc uint[] { 8, _serial };
            Io(Code(3, Write), ready, 8); // older drivers don't have it
            for (int i = 0; i < 20 && Slot < 0; i++)
            {
                uint* index = stackalloc uint[] { 12, _serial, 0 };
                if (Io(Code(0x206, ReadWrite), index, 12)) Slot = (int)index[2];
                else Thread.Sleep(50);
            }
        }
        catch { CloseHandle(_bus); throw; }
        new Thread(Listen) { IsBackground = true, Name = "vexel-vpad" }.Start();
    }

    public void Send(in GamepadState s)
    {
        byte* r = stackalloc byte[20];
        *(uint*)r = 20; *(uint*)(r + 4) = _serial;
        *(ushort*)(r + 8) = Buttons(s.Buttons);
        r[10] = Trigger(s.LeftTrigger); r[11] = Trigger(s.RightTrigger);
        *(short*)(r + 12) = Axis(s.LeftX); *(short*)(r + 14) = Axis(s.LeftY); *(short*)(r + 16) = Axis(s.RightX); *(short*)(r + 18) = Axis(s.RightY);
        Io(Code(0x201, Write), r, 20);
    }

    /// <summary>As XInput has them (<see cref="XInputBackend.Map"/> the other way). Public for tests.</summary>
    public static ushort Buttons(GamepadButtons b)
    {
        int o = 0;
        foreach (var (g, bit) in Bits) if ((b & g) != 0) o |= bit;
        return (ushort)o;
    }
    private static readonly (GamepadButtons, int)[] Bits =
    [
        (GamepadButtons.DPadUp, 1), (GamepadButtons.DPadDown, 2), (GamepadButtons.DPadLeft, 4), (GamepadButtons.DPadRight, 8), (GamepadButtons.Menu, 0x10), (GamepadButtons.View, 0x20),
        (GamepadButtons.LeftThumb, 0x40), (GamepadButtons.RightThumb, 0x80), (GamepadButtons.LeftShoulder, 0x100), (GamepadButtons.RightShoulder, 0x200), (GamepadButtons.Nexus, 0x400),
        (GamepadButtons.A, 0x1000), (GamepadButtons.B, 0x2000), (GamepadButtons.X, 0x4000), (GamepadButtons.Y, 0x8000),
    ];
    internal static short Axis(float v) => (short)Math.Round(Math.Clamp(v, -1, 1) * 32767);
    internal static byte Trigger(float v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);

    private void Listen()
    {
        byte* n = stackalloc byte[12];
        while (!_closing)
        {
            new Span<byte>(n, 12).Clear();
            *(uint*)n = 12; *(uint*)(n + 4) = _serial;
            if (Io(Code(0x200, ReadWrite), n, 12)) Rumble?.Invoke(n[8] / 255f, n[9] / 255f);
            else if (!_closing) Thread.Sleep(200);
        }
    }

    private bool Io(uint code, void* data, uint size)
    {
        var done = CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);
        try
        {
            var o = new Overlapped { Event = done };
            uint got;
            if (DeviceIoControl(_bus, code, data, size, data, size, &got, &o)) return true;
            if (Marshal.GetLastPInvokeError() != 997) return false; // ERROR_IO_PENDING
            return GetOverlappedResult(_bus, &o, &got, true);
        }
        finally { CloseHandle(done); }
    }

    public void Dispose()
    {
        _closing = true;
        uint* u = stackalloc uint[] { 8, _serial };
        Io(Code(1, Write), u, 8);
        CloseHandle(_bus);
    }

    private static string? Path()
    {
        var g = Bus;
        var set = SetupDiGetClassDevsW(&g, IntPtr.Zero, IntPtr.Zero, 0x12); // present, device interfaces
        if (set == -1) return null;
        try
        {
            var i = new InterfaceData { Size = (uint)sizeof(InterfaceData) };
            if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, &g, 0, &i)) return null;
            uint need;
            SetupDiGetDeviceInterfaceDetailW(set, &i, null, 0, &need, IntPtr.Zero);
            if (need is < 8 or > 4096) return null;
            byte* b = stackalloc byte[(int)need];
            *(uint*)b = 8; // the size of the structure's fixed part on 64-bit Windows
            return SetupDiGetDeviceInterfaceDetailW(set, &i, b, need, &need, IntPtr.Zero) ? new string((char*)(b + 4)) : null;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Overlapped { public IntPtr Internal, InternalHigh, Offset, Event; }
    [StructLayout(LayoutKind.Sequential)] private struct InterfaceData { public uint Size; public Guid Class; public uint Flags; public IntPtr Reserved; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(IntPtr h, uint code, void* input, uint inputSize, void* output, uint outputSize, uint* got, Overlapped* o);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(IntPtr h, Overlapped* o, uint* got, bool wait);
    [DllImport("kernel32.dll")] private static extern IntPtr CreateEventW(IntPtr security, bool manual, bool initial, IntPtr name);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("setupapi.dll")] private static extern IntPtr SetupDiGetClassDevsW(Guid* g, IntPtr enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll")] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, Guid* g, uint index, InterfaceData* data);
    [DllImport("setupapi.dll")] private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, InterfaceData* data, byte* detail, uint size, uint* need, IntPtr device);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
}

/// <summary>
/// Windows: HidHide, when you've installed it, keeps the real controller from games while the virtual one stands in for it
/// (or they'd see both). Set through its own command-line tool; what was hidden is shown again when the game ends, or the
/// next time Vexel starts if it didn't get to.
/// </summary>
public static class HidHide
{
    private static string Marker => System.IO.Path.Combine(Config.AppPaths.Root, "hidden-controllers.txt");

    public static string? Tool
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            string p = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return new[] { "x64", "" }.Select(d => System.IO.Path.Combine(p, "Nefarius Software Solutions", "HidHide", d, "HidHideCLI.exe"))
                .Concat([System.IO.Path.Combine(p, "Nefarius Software Solutions e.U", "HidHideCLI", "HidHideCLI.exe")]).FirstOrDefault(File.Exists);
        }
    }

    /// <summary>Hides every game controller from everything but Vexel. Null when it worked.</summary>
    public static string? Hide()
    {
        if (Tool is not { } tool) return "HidHide isn't installed";
        var ids = Devices(Run(tool, "--dev-gaming"));
        if (ids.Count == 0) return "HidHide found no controller";
        // Ones you hide yourself stay as they are.
        string already = Run(tool, "--dev-list");
        ids = ids.Where(id => !already.Contains(id, StringComparison.OrdinalIgnoreCase)).ToList();
        File.WriteAllLines(Marker, ids);
        Run(tool, "--app-reg", Environment.ProcessPath ?? "");
        foreach (var id in ids) Run(tool, "--dev-hide", id);
        Run(tool, "--cloak-on");
        return null;
    }

    public static void Show()
    {
        if (!File.Exists(Marker) || Tool is not { } tool) return;
        foreach (var id in File.ReadAllLines(Marker).Where(l => l.Length > 0)) Run(tool, "--dev-unhide", id);
        Run(tool, "--app-unreg", Environment.ProcessPath ?? "");
        File.Delete(Marker);
    }

    /// <summary>The instance paths in its list of gaming devices, the virtual ones left out. Public for tests.</summary>
    public static IReadOnlyList<string> Devices(string json)
    {
        int at = json.IndexOf('[');
        if (at < 0) return [];
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json[at..]);
            var list = new List<string>();
            foreach (var group in doc.RootElement.EnumerateArray())
                if (group.TryGetProperty("devices", out var devices) && devices.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var d in devices.EnumerateArray())
                    {
                        if (d.TryGetProperty("present", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.False) continue;
                        foreach (var n in new[] { "deviceInstancePath", "baseContainerDeviceInstancePath" })
                            if (d.TryGetProperty(n, out var v) && v.GetString() is { Length: > 0 } id && !list.Contains(id) && !id.Contains("ViGEm", StringComparison.OrdinalIgnoreCase)) list.Add(id);
                    }
            return list;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return []; }
    }

    private static string Run(string tool, params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(tool, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return "";
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            return p.WaitForExit(5000) ? read.Result : "";
        }
        catch (System.ComponentModel.Win32Exception) { return ""; }
    }
}

/// <summary>Linux: a virtual Xbox 360 controller through uinput (Steam's own udev rules let you open it).</summary>
public sealed unsafe class UinputPad : IVirtualPad
{
    public const string Name = "Vexel Controller";
    private readonly int _fd;
    private GamepadState _last;
    public Action<float, float>? Rumble { get; set; }
    public int Slot => -1;

    private static readonly (GamepadButtons B, ushort Code)[] Keys =
    [
        (GamepadButtons.A, 0x130), (GamepadButtons.B, 0x131), (GamepadButtons.X, 0x133), (GamepadButtons.Y, 0x134), (GamepadButtons.LeftShoulder, 0x136), (GamepadButtons.RightShoulder, 0x137),
        (GamepadButtons.View, 0x13A), (GamepadButtons.Menu, 0x13B), (GamepadButtons.Nexus, 0x13C), (GamepadButtons.LeftThumb, 0x13D), (GamepadButtons.RightThumb, 0x13E),
    ];

    public static bool Available
    {
        get { if (!OperatingSystem.IsLinux()) return false; int fd = open("/dev/uinput", 0x801); if (fd >= 0) close(fd); return fd >= 0; } // O_WRONLY | O_NONBLOCK
    }

    public UinputPad()
    {
        _fd = open("/dev/uinput", 0x801);
        if (_fd < 0) throw new InvalidOperationException("/dev/uinput can't be opened");
        foreach (int ev in new[] { 1, 3 }) ioctl(_fd, 0x40045564, ev);
        foreach (var (_, code) in Keys) ioctl(_fd, 0x40045565, code);
        foreach (int abs in new[] { 0, 1, 2, 3, 4, 5, 0x10, 0x11 })
        {
            ioctl(_fd, 0x40045567, abs);
            byte* setup = stackalloc byte[28];
            new Span<byte>(setup, 28).Clear();
            *(ushort*)setup = (ushort)abs;
            int* info = (int*)(setup + 4); // value, minimum, maximum, fuzz, flat, resolution
            (info[1], info[2]) = abs is 2 or 5 ? (0, 255) : abs >= 0x10 ? (-1, 1) : (-32768, 32767);
            if (abs is 0 or 1 or 3 or 4) (info[3], info[4]) = (16, 128);
            ioctlp(_fd, 0x401C5504, setup);
        }
        byte* dev = stackalloc byte[92];
        new Span<byte>(dev, 92).Clear();
        *(ushort*)dev = 3; *(ushort*)(dev + 2) = 0x045E; *(ushort*)(dev + 4) = 0x028E; *(ushort*)(dev + 6) = 0x0110;
        Encoding.ASCII.GetBytes(Name, new Span<byte>(dev + 8, 79));
        if (ioctlp(_fd, 0x405C5503, dev) < 0 || ioctl(_fd, 0x5501, 0) < 0) { close(_fd); throw new InvalidOperationException("uinput refused"); }
    }

    public void Send(in GamepadState s)
    {
        var events = stackalloc byte[24 * 24];
        int n = 0;
        void Put(byte* to, ushort type, ushort code, int value) { new Span<byte>(to, 24).Clear(); *(ushort*)(to + 16) = type; *(ushort*)(to + 18) = code; *(int*)(to + 20) = value; }
        foreach (var (b, code) in Keys)
            if ((s.Buttons & b) != (_last.Buttons & b)) Put(events + 24 * n++, 1, code, (s.Buttons & b) != 0 ? 1 : 0);
        foreach (var (code, now, was) in Axes(s).Zip(Axes(_last), (a, b) => (a.Code, a.Value, b.Value)))
            if (now != was) Put(events + 24 * n++, 3, code, now);
        if (n == 0) return;
        Put(events + 24 * n++, 0, 0, 0);
        write(_fd, events, (nuint)(24 * n));
        _last = s;
    }

    /// <summary>Every axis's value (Linux has Y downwards). Public for tests.</summary>
    public static IReadOnlyList<(ushort Code, int Value)> Axes(GamepadState s)
    {
        int Hat(GamepadButtons minus, GamepadButtons plus) => ((s.Buttons & plus) != 0 ? 1 : 0) - ((s.Buttons & minus) != 0 ? 1 : 0);
        return
        [
            (0, ViGEmPad.Axis(s.LeftX)), (1, -ViGEmPad.Axis(s.LeftY)), (2, ViGEmPad.Trigger(s.LeftTrigger)), (3, ViGEmPad.Axis(s.RightX)), (4, -ViGEmPad.Axis(s.RightY)), (5, ViGEmPad.Trigger(s.RightTrigger)),
            (0x10, Hat(GamepadButtons.DPadLeft, GamepadButtons.DPadRight)), (0x11, Hat(GamepadButtons.DPadUp, GamepadButtons.DPadDown)),
        ];
    }

    public void Dispose() { ioctl(_fd, 0x5502, 0); close(_fd); }

    [DllImport("libc", SetLastError = true)] internal static extern int open([MarshalAs(UnmanagedType.LPStr)] string path, int flags);
    [DllImport("libc")] internal static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] internal static extern nint read(int fd, byte* buf, nuint n);
    [DllImport("libc")] private static extern nint write(int fd, byte* buf, nuint n);
    [DllImport("libc", EntryPoint = "ioctl")] internal static extern int ioctl(int fd, nuint request, nint arg);
    [DllImport("libc", EntryPoint = "ioctl")] internal static extern int ioctlp(int fd, nuint request, byte* arg);
}

/// <summary>Linux: controllers read straight from the kernel and held for Vexel alone, so a game only sees the virtual one.</summary>
public sealed unsafe class GrabbedPads : IGamepadBackend
{
    private sealed class Pad
    {
        public int Fd;
        public bool PlayStation;
        public GamepadState State;
        public byte Paddles;
        public readonly int[] Min = new int[0x12], Max = new int[0x12];
    }

    private readonly Pad?[] _pads = new Pad?[4];
    private readonly HashSet<string> _seen = [];
    private long _nextScan;
    private readonly byte[] _buf = new byte[24 * 64];
    public string Name => "Linux input";
    public int MaxPads => 4;

    public GrabbedPads() { if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException(); Scan(); }
    public bool Any => _pads.Any(p => p is not null);

    private void Scan()
    {
        _nextScan = Environment.TickCount64 + 2000;
        string[] files;
        try { files = Directory.GetFiles("/dev/input", "event*"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        _seen.RemoveWhere(f => !files.Contains(f));
        foreach (var f in files)
        {
            int slot = Array.IndexOf(_pads, null);
            if (slot < 0 || !_seen.Add(f)) continue;
            int fd = UinputPad.open(f, 0x800); // read, non-blocking
            if (fd < 0) continue;
            byte* keys = stackalloc byte[96];
            byte* name = stackalloc byte[128];
            byte* id = stackalloc byte[8];
            new Span<byte>(keys, 96).Clear(); new Span<byte>(name, 128).Clear();
            bool pad = UinputPad.ioctlp(fd, Bit(1, 96), keys) >= 0 && (keys[0x130 / 8] & 1) != 0; // BTN_SOUTH
            UinputPad.ioctlp(fd, 0x80804506, name);
            string called = Marshal.PtrToStringUTF8((IntPtr)name) ?? "";
            if (!pad || called == UinputPad.Name || called.Contains("Steam Virtual", StringComparison.OrdinalIgnoreCase) || UinputPad.ioctl(fd, 0x40044590, 1) < 0) { UinputPad.close(fd); continue; }
            var p = new Pad { Fd = fd };
            if (UinputPad.ioctlp(fd, 0x80084502, id) >= 0) p.PlayStation = *(ushort*)(id + 2) == 0x054C;
            int* info = stackalloc int[6];
            foreach (int a in new[] { 0, 1, 2, 3, 4, 5 })
                if (UinputPad.ioctlp(fd, (nuint)(0x80184540 + a), (byte*)info) >= 0) (p.Min[a], p.Max[a]) = (info[1], info[2]);
            _pads[slot] = p;
        }
    }

    private static nuint Bit(int ev, int size) => 0x80000000u | ((uint)size << 16) | (0x45u << 8) | (uint)(0x20 + ev);

    public void Poll(Span<GamepadState> states, Span<bool> connected)
    {
        if (Environment.TickCount64 >= _nextScan) Scan();
        for (int i = 0; i < 4; i++)
        {
            connected[i] = false;
            if (_pads[i] is not { } p) continue;
            fixed (byte* b = _buf)
                while (true)
                {
                    nint n = UinputPad.read(p.Fd, b, (nuint)_buf.Length);
                    if (n == 0 || n < 0 && Marshal.GetLastPInvokeError() == 19) { UinputPad.close(p.Fd); _pads[i] = null; p = null!; break; } // gone
                    if (n < 24) break;
                    for (int e = 0; e + 24 <= n; e += 24) Event(p, *(ushort*)(b + e + 16), *(ushort*)(b + e + 18), *(int*)(b + e + 20));
                    if (n < _buf.Length) break;
                }
            if (p is null) continue;
            connected[i] = true;
            states[i] = p.State with { Index = (byte)i };
        }
    }

    private static void Event(Pad p, ushort type, ushort code, int v)
    {
        if (type == 1)
        {
            if (code is >= 0x2C4 and <= 0x2C7) { byte bit = (byte)(1 << (code - 0x2C4)); p.Paddles = v != 0 ? (byte)(p.Paddles | bit) : (byte)(p.Paddles & ~bit); return; }
            var b = Key(code, p.PlayStation);
            p.State = p.State with { Buttons = v != 0 ? p.State.Buttons | b : p.State.Buttons & ~b };
        }
        else if (type == 3) p.State = Abs(p.State, code, v, code < 0x12 ? p.Min[code] : 0, code < 0x12 ? p.Max[code] : 0);
    }

    /// <summary>The kernel's names are by place; on Xbox pads its X and Y codes are by letter. Public for tests.</summary>
    public static GamepadButtons Key(ushort code, bool playStation) => code switch
    {
        0x130 => GamepadButtons.A, 0x131 => GamepadButtons.B, 0x133 => playStation ? GamepadButtons.Y : GamepadButtons.X, 0x134 => playStation ? GamepadButtons.X : GamepadButtons.Y,
        0x136 => GamepadButtons.LeftShoulder, 0x137 => GamepadButtons.RightShoulder, 0x13A => GamepadButtons.View, 0x13B => GamepadButtons.Menu, 0x13C => GamepadButtons.Nexus,
        0x13D => GamepadButtons.LeftThumb, 0x13E => GamepadButtons.RightThumb,
        0x220 => GamepadButtons.DPadUp, 0x221 => GamepadButtons.DPadDown, 0x222 => GamepadButtons.DPadLeft, 0x223 => GamepadButtons.DPadRight,
        _ => GamepadButtons.None,
    };

    /// <summary>Public for tests.</summary>
    public static GamepadState Abs(GamepadState s, ushort code, int v, int min, int max)
    {
        float Unit() => max > min ? Math.Clamp((v - min) / (float)(max - min), 0, 1) : 0;
        float Stick() => max > min ? Math.Clamp(Unit() * 2 - 1, -1, 1) : 0;
        GamepadButtons Hat(GamepadButtons minus, GamepadButtons plus) => (s.Buttons & ~(minus | plus)) | (v < 0 ? minus : v > 0 ? plus : GamepadButtons.None);
        return code switch
        {
            0 => s with { LeftX = Stick() }, 1 => s with { LeftY = -Stick() }, 2 => s with { LeftTrigger = Unit() },
            3 => s with { RightX = Stick() }, 4 => s with { RightY = -Stick() }, 5 => s with { RightTrigger = Unit() },
            0x10 => s with { Buttons = Hat(GamepadButtons.DPadLeft, GamepadButtons.DPadRight) }, 0x11 => s with { Buttons = Hat(GamepadButtons.DPadUp, GamepadButtons.DPadDown) },
            _ => s,
        };
    }

    public void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs) { }
    public PadExtras Extras(int pad) => pad is >= 0 and < 4 && _pads[pad] is { } p ? new PadExtras(p.Paddles, 0, 0, false, p.PlayStation ? PadKind.PlayStation : PadKind.Xbox) : default;
    public void Dispose() { foreach (var p in _pads) if (p is not null) { UinputPad.ioctl(p.Fd, 0x40044590, 0); UinputPad.close(p.Fd); } Array.Clear(_pads); }
}

/// <summary>Windows: XInput without one slot (the virtual controller's own).</summary>
public sealed class WithoutSlot(IGamepadBackend inner, int slot) : IGamepadBackend
{
    public string Name => inner.Name;
    public int MaxPads => inner.MaxPads;
    public void Poll(Span<GamepadState> states, Span<bool> connected) { inner.Poll(states, connected); if (slot >= 0 && slot < connected.Length) connected[slot] = false; }
    public void Rumble(int pad, float low, float high, float leftTrigger, float rightTrigger, int durationMs) { if (pad != slot) inner.Rumble(pad, low, high, leftTrigger, rightTrigger, durationMs); }
    public PadExtras Extras(int pad) => inner.Extras(pad);
    public void EnableGyro(bool on) => inner.EnableGyro(on);
    public void Dispose() => inner.Dispose();
}
