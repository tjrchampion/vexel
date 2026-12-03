using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace XStream.Core.Handheld;

/// <summary>
/// Windows: counts each program's frames from Windows' own events (ETW: DXGI, Direct3D 9, and the graphics kernel for
/// Vulkan and OpenGL), as Microsoft's and Intel's PresentMon does. Needs admin rights, so it runs in Vexel's helper
/// (<see cref="ElevatedHelper"/>). Counts only; nothing is read from or put into any program.
/// </summary>
internal sealed unsafe class FrameCounter : IDisposable
{
    private const string Session = "VexelFrames";
    private static readonly Guid Dxgi = new("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9"), D3D9 = new("783aca0a-790e-4d7f-8451-aa850511c6b9"), Kernel = new("802ec45a-1e99-4b83-9920-87c98277ba9d");
    private static FrameCounter? _live;
    private readonly ulong _session;
    private ulong _trace;
    private readonly ConcurrentDictionary<uint, Queue<long>> _frames = new(), _kernel = new();

    /// <summary>This program's frames in the last second (starts counting the first time).</summary>
    public static int Read(uint pid)
    {
        _live ??= new FrameCounter();
        int n = Count(_live._frames, pid);
        return n > 0 ? n : Count(_live._kernel, pid);
    }

    private static int Count(ConcurrentDictionary<uint, Queue<long>> all, uint pid)
    {
        if (!all.TryGetValue(pid, out var q)) return 0;
        lock (q) { Trim(q); return q.Count; }
    }

    private static void Trim(Queue<long> q) { long now = Environment.TickCount64; while (q.Count > 0 && now - q.Peek() > 1000) q.Dequeue(); }

    private FrameCounter()
    {
        _session = Start();
        foreach (var (id, keyword) in new[] { (Dxgi, 0UL), (D3D9, 0UL), (Kernel, 0x8000000UL) })
        {
            var g = id;
            EnableTraceEx2(_session, &g, 1, 4, keyword, 0, 0, IntPtr.Zero);
        }
        var ready = new ManualResetEventSlim();
        new Thread(() => Follow(ready)) { IsBackground = true, Name = "vexel-frames" }.Start();
        ready.Wait(2000);
    }

    /// <summary>EVENT_TRACE_PROPERTIES (120 bytes on 64-bit), then room for the session's name.</summary>
    private static byte[] Properties()
    {
        var p = new byte[120 + 2 * (Session.Length + 1) + 2];
        BitConverter.TryWriteBytes(p.AsSpan(0), (uint)p.Length); // Wnode.BufferSize
        BitConverter.TryWriteBytes(p.AsSpan(40), 1u);            // ClientContext: the performance counter's clock
        BitConverter.TryWriteBytes(p.AsSpan(44), 0x20000u);      // Flags: WNODE_FLAG_TRACED_GUID
        BitConverter.TryWriteBytes(p.AsSpan(48), 64u);           // BufferSize (KB)
        BitConverter.TryWriteBytes(p.AsSpan(52), 4u);
        BitConverter.TryWriteBytes(p.AsSpan(56), 32u);
        BitConverter.TryWriteBytes(p.AsSpan(64), 0x100u);        // LogFileMode: real time
        BitConverter.TryWriteBytes(p.AsSpan(68), 1u);            // FlushTimer (seconds)
        BitConverter.TryWriteBytes(p.AsSpan(116), 120u);         // LoggerNameOffset
        return p;
    }

    private static ulong Start()
    {
        for (int i = 0; ; i++)
        {
            var p = Properties();
            ulong h = 0;
            uint r;
            fixed (byte* b = p) r = StartTraceW(&h, Session, b);
            if (r == 0) return h;
            if (r != 183 || i > 0) throw new InvalidOperationException("Windows' frame events refused: " + r);
            Stop(); // one left from a crash
        }
    }

    private static void Stop() { var p = Properties(); fixed (byte* b = p) ControlTraceW(0, Session, b, 1); }

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct Logfile
    {
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint Mode;
        [FieldOffset(424)] public IntPtr Callback;
        [FieldOffset(440)] public IntPtr Context;
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(byte* e)
    {
        try
        {
            if (_live is not { } me) return;
            uint pid = *(uint*)(e + 12);
            ushort id = *(ushort*)(e + 40);
            var provider = *(Guid*)(e + 24);
            ConcurrentDictionary<uint, Queue<long>>? into =
                provider == Dxgi ? id is 42 or 55 ? me._frames : null : provider == D3D9 ? id == 1 ? me._frames : null : provider == Kernel && id == 184 ? me._kernel : null;
            if (into is null) return;
            var q = into.GetOrAdd(pid, _ => new Queue<long>());
            lock (q) { Trim(q); q.Enqueue(Environment.TickCount64); }
        }
        catch { } // never let anything out into Windows' thread
    }

    private void Follow(ManualResetEventSlim ready)
    {
        IntPtr name = Marshal.StringToHGlobalUni(Session);
        try
        {
            var log = new Logfile { LoggerName = name, Mode = 0x100 | 0x10000000, Callback = (IntPtr)(delegate* unmanaged<byte*, void>)&OnEvent };
            _live = this;
            _trace = OpenTraceW(&log);
            ready.Set();
            if (_trace == ulong.MaxValue) return;
            ulong t = _trace;
            ProcessTrace(&t, 1, IntPtr.Zero, IntPtr.Zero); // until the session stops
        }
        finally { ready.Set(); Marshal.FreeHGlobal(name); }
    }

    public static void End() { if (_live is not null) Stop(); _live = null; }
    public void Dispose() => End();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint StartTraceW(ulong* handle, string name, byte* properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern uint ControlTraceW(ulong handle, string name, byte* properties, uint control);
    [DllImport("advapi32.dll")] private static extern uint EnableTraceEx2(ulong handle, Guid* provider, uint control, byte level, ulong any, ulong all, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll")] private static extern ulong OpenTraceW(Logfile* log);
    [DllImport("advapi32.dll")] private static extern uint ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);
}
