using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XStream.Core.Native;
using XStream.Core.PlayStation.Testing;

namespace XStream.Core.PlayStation;

/// <summary>
/// Where vexel-ps is. PlayStation pairing and streaming run in that separate program (AGPL-3.0, based on chiaki-ng;
/// see helpers/vexel-ps), which Vexel starts and talks to over a pipe. Looked for in order: XSTREAM_PS_HELPER (a
/// file), next to Vexel (the Mac app, the Linux AppImage), the native libraries folder (Windows unpacks it there),
/// then a developer build in .cache/ps-helper/&lt;rid&gt; above the app.
/// </summary>
public static class PsHelperLocator
{
    public static string FileName => OperatingSystem.IsWindows() ? "vexel-ps.exe" : "vexel-ps";

    public static string Rid =>
        OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64";

    public const string MissingMessage =
        "The PlayStation helper isn't installed. Vexel streams a PlayStation through vexel-ps, a separate program " +
        "that comes with Vexel's releases; this copy of Vexel doesn't have it. Finding consoles still works.";

    public const string LicenceNote =
        "PlayStation streaming uses vexel-ps, a separate AGPL-3.0 program based on chiaki-ng. Source: github.com/streetpea/chiaki-ng and helpers/vexel-ps in Vexel's repository.";

    /// <summary>XSTREAM_PS_FAKE=1 (testing): the helper pretends to be a console (vexel-ps --fake), or Vexel's own pretend helper without it.</summary>
    public static bool FakeRequested => Environment.GetEnvironmentVariable("XSTREAM_PS_FAKE") is "1" or "true";

    public static string? Find()
    {
        if (Environment.GetEnvironmentVariable("XSTREAM_PS_HELPER") is { Length: > 0 } env)
            return File.Exists(env) ? Path.GetFullPath(env) : null;
        var dirs = new List<string> { AppContext.BaseDirectory };
        dirs.AddRange(NativeLibs.SearchDirectories);
        foreach (var d in dirs)
        {
            var f = Path.Combine(d, FileName);
            if (File.Exists(f)) return f;
        }
        // A developer build: <repo>/.cache/ps-helper/<rid>/vexel-ps, a few folders above bin/Debug/net10.0.
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var f = Path.Combine(dir.FullName, ".cache", "ps-helper", Rid, FileName);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    public static bool Available => Find() is not null || FakeRequested;
}

/// <summary>
/// One running vexel-ps and the pipe to it (docs/PS-HELPER-PROTOCOL.md). Control messages, video and audio arrive on
/// a reader task and are raised as events there (keep handlers quick); <see cref="Send"/> and <see cref="SendPad"/>
/// may be called from any thread. Disposing closes the pipe, which ends the helper (and stops anything it was doing).
/// </summary>
public sealed class PsHelperClient : IDisposable
{
    private readonly Stream _toHelper, _fromHelper;
    private readonly Process? _process;
    private readonly IDisposable? _owned;
    private readonly object _writeLock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<JsonObject> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<(Func<JsonObject, bool> match, TaskCompletionSource<JsonObject> tcs)> _waiters = [];
    private int _disposed;
    private volatile bool _closing;

    /// <summary>A control message (its "type" and fields).</summary>
    public event Action<JsonObject>? Message;
    public event Action<PsVideoUnit>? Video;
    public event Action<PsAudioPacket>? Audio;
    /// <summary>Haptics PCM (protocol 2, when the stream asked for it).</summary>
    public event Action<PsHapticsPacket>? Haptics;
    /// <summary>A log line from the helper (or about it).</summary>
    public event Action<string>? Log;
    /// <summary>The pipe closed: the helper exited (or crashed). Null when it was Vexel that closed it.</summary>
    public event Action<string?>? Closed;

    /// <summary>The helper's "ready" message (version, protocol, chiaki-ng commit, fake).</summary>
    public Task<JsonObject> Ready => _ready.Task;
    public bool IsClosed { get; private set; }

    /// <summary>Talk to a helper over these streams (tests, the in-process pretend helper).</summary>
    public PsHelperClient(Stream toHelper, Stream fromHelper, Process? process = null, IDisposable? owned = null)
    {
        _toHelper = toHelper; _fromHelper = fromHelper; _process = process; _owned = owned;
        _ = Task.Run(ReadLoop);
    }

    /// <summary>
    /// Start vexel-ps. Throws <see cref="PsHelperMissingException"/> when it isn't on this computer. With
    /// <paramref name="fake"/> (or XSTREAM_PS_FAKE=1) it pretends to be a console; if the program is missing then,
    /// Vexel's own in-process pretend helper stands in.
    /// </summary>
    public static PsHelperClient Start(bool? fake = null, string? fakeVideo = null, string? path = null)
    {
        bool isFake = fake ?? PsHelperLocator.FakeRequested;
        var exe = path ?? PsHelperLocator.Find();
        if (exe is null)
        {
            if (isFake) return PsFakeHelper.Connect();
            throw new PsHelperMissingException(PsHelperLocator.MissingMessage);
        }
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        if (isFake)
        {
            psi.ArgumentList.Add("--fake");
            // A picture Vexel's decoders can show: the test pattern, unless XSTREAM_PS_FAKE_VIDEO names another H.264 file.
            fakeVideo ??= Environment.GetEnvironmentVariable("XSTREAM_PS_FAKE_VIDEO") is { Length: > 0 } fv ? fv : PsFakeHelper.PatternFile();
            if (fakeVideo is { Length: > 0 }) { psi.ArgumentList.Add("--fake-video"); psi.ArgumentList.Add(fakeVideo); }
        }
        Process p;
        try { p = Process.Start(psi) ?? throw new PsHelperMissingException(PsHelperLocator.MissingMessage); }
        catch (System.ComponentModel.Win32Exception e) { throw new PsHelperMissingException($"{PsHelperLocator.MissingMessage} ({exe}: {e.Message})"); }
        var client = new PsHelperClient(p.StandardInput.BaseStream, p.StandardOutput.BaseStream, p);
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await p.StandardError.ReadLineAsync()) is not null) client.Log?.Invoke("vexel-ps: " + line);
            }
            catch (Exception) { }
        });
        return client;
    }

    /// <summary>Wait for the helper's "ready" (a few seconds at most); fails with a message for people if it never comes.</summary>
    public async Task<JsonObject> WaitReadyAsync(CancellationToken ct = default)
    {
        JsonObject ready;
        try { ready = await Ready.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false); }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException)
        {
            throw new PsHelperMissingException("The PlayStation helper (vexel-ps) didn't start properly. Reinstall Vexel.");
        }
        Protocol = (int?)ready["protocol"] ?? 1;
        if (Protocol < PsHelperProtocol.Version)
            Log?.Invoke($"vexel-ps speaks protocol {Protocol}, Vexel {PsHelperProtocol.Version}: haptics, motion timing and the microphone need a newer helper.");
        else if (Protocol > PsHelperProtocol.Version)
            Log?.Invoke($"vexel-ps speaks protocol {Protocol}, Vexel {PsHelperProtocol.Version}: some things may not work. Update Vexel.");
        return ready;
    }

    public void Send(JsonObject message) => Write(PsHelperProtocol.ControlFrame(message));

    public void Send(string type, params (string key, JsonNode? value)[] fields) => Send(PsHelperProtocol.Message(type, fields));

    /// <summary>The protocol version the helper said it speaks in "ready" (1 until then).</summary>
    public int Protocol { get; private set; } = 1;

    public void SendPad(in PsControllerState s) => Write(PsHelperProtocol.Frame(PsHelperProtocol.PadKind, PsHelperProtocol.Pad(s)));

    /// <summary>One microphone packet (protocol 2): Opus, 48 kHz stereo, 10 ms, 40 bytes (<see cref="PsMicEncoder"/>).</summary>
    public void SendMic(uint seq, ReadOnlySpan<byte> opus) => Write(PsHelperProtocol.Frame(PsHelperProtocol.Mic, PsHelperProtocol.MicPayload(seq, opus)));

    private void Write(byte[] frame)
    {
        if (IsClosed) return;
        lock (_writeLock)
            try { _toHelper.Write(frame); _toHelper.Flush(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>
    /// The next control message <paramref name="match"/> accepts. Ask before sending what it answers, so the answer
    /// can't be missed. Fails with <see cref="PsException"/> on timeout or if the helper goes away.
    /// </summary>
    public Task<JsonObject> WaitFor(Func<JsonObject, bool> match, TimeSpan timeout, string what, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters)
        {
            if (IsClosed) { tcs.SetException(new PsException("The PlayStation helper stopped unexpectedly.")); return tcs.Task; }
            _waiters.Add((match, tcs));
        }
        return Wrap();
        async Task<JsonObject> Wrap()
        {
            try { return await tcs.Task.WaitAsync(timeout, ct); }
            catch (TimeoutException) { throw new PsException(what); }
            finally { lock (_waiters) _waiters.RemoveAll(w => w.tcs == tcs); }
        }
    }

    /// <summary>The "type" of a control message.</summary>
    public static string TypeOf(JsonObject m) => m["type"]?.GetValue<string>() ?? "";

    private async Task ReadLoop()
    {
        string? why = null;
        try
        {
            while (!_stop.IsCancellationRequested && await PsHelperProtocol.ReadFrameAsync(_fromHelper, _stop.Token) is var (kind, payload))
                switch (kind)
                {
                    case PsHelperProtocol.Control:
                        JsonObject? m = null;
                        try { m = JsonNode.Parse(Encoding.UTF8.GetString(payload)) as JsonObject; } catch (JsonException) { }
                        if (m is null) { Log?.Invoke("vexel-ps sent a control frame that isn't JSON"); break; }
                        OnControl(m);
                        break;
                    case PsHelperProtocol.Video:
                        if (PsHelperProtocol.ParseVideo(payload) is { } v) Video?.Invoke(v);
                        break;
                    case PsHelperProtocol.Audio:
                        if (PsHelperProtocol.ParseAudio(payload) is { } a) Audio?.Invoke(a);
                        break;
                    case PsHelperProtocol.Haptics:
                        if (PsHelperProtocol.ParseHaptics(payload) is { } h) Haptics?.Invoke(h);
                        break;
                    // Other kinds: from a newer helper; ignored.
                }
            if (!_closing) why = "The PlayStation helper stopped.";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException)
        {
            if (!_closing) why = "Lost the PlayStation helper: " + e.Message;
        }
        List<TaskCompletionSource<JsonObject>> pending;
        lock (_waiters) { IsClosed = true; pending = _waiters.Select(w => w.tcs).ToList(); _waiters.Clear(); }
        foreach (var t in pending) t.TrySetException(new PsException(why ?? "The PlayStation helper was closed."));
        _ready.TrySetException(new InvalidOperationException("closed before ready"));
        Closed?.Invoke(why);
    }

    private void OnControl(JsonObject m)
    {
        string type = TypeOf(m);
        if (type == "ready") _ready.TrySetResult(m);
        if (type == "log" && m["message"]?.GetValue<string>() is { } line) Log?.Invoke(line);
        Message?.Invoke(m);
        List<TaskCompletionSource<JsonObject>> hit;
        lock (_waiters) hit = _waiters.Where(w => w.match(m)).Select(w => w.tcs).ToList();
        foreach (var t in hit) t.TrySetResult(m);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        try { Send("exit"); } catch { }
        _closing = true;
        lock (_writeLock) try { _toHelper.Dispose(); } catch { }
        if (_process is { } p)
        {
            try { if (!p.WaitForExit(3000)) p.Kill(entireProcessTree: true); } catch (Exception) { }
        }
        _stop.Cancel();
        try { _fromHelper.Dispose(); } catch { }
        _owned?.Dispose();
        _process?.Dispose();
    }

    /// <summary>Two one-way in-process pipes (the pretend helper runs on the other end).</summary>
    internal static (Stream clientWrite, Stream helperRead, Stream helperWrite, Stream clientRead, IDisposable owner) InProcessPipes()
    {
        var toHelper = new AnonymousPipeServerStream(PipeDirection.Out);
        var helperIn = new AnonymousPipeClientStream(PipeDirection.In, toHelper.ClientSafePipeHandle);
        var fromHelper = new AnonymousPipeServerStream(PipeDirection.In);
        var helperOut = new AnonymousPipeClientStream(PipeDirection.Out, fromHelper.ClientSafePipeHandle);
        return (toHelper, helperIn, helperOut, fromHelper, new Owner([toHelper, helperIn, fromHelper, helperOut]));
    }

    private sealed class Owner(IDisposable[] items) : IDisposable
    {
        public void Dispose() { foreach (var i in items) try { i.Dispose(); } catch { } }
    }
}
