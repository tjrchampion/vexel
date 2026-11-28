using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace XStream.Core.Live;

/// <summary>A server refused or dropped the stream; <see cref="Exception.Message"/> is plain enough to show.</summary>
public sealed class RtmpException(string message, bool keyProblem = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>Most likely the stream key (rejected, or the server hung up right after publish, as Twitch does).</summary>
    public bool KeyProblem { get; } = keyProblem;
}

public sealed record RtmpOptions
{
    /// <summary>How long connecting, the handshake and each setup step may take.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Overrides the TLS certificate check (tests use a self-signed certificate). Null: the system's normal check.</summary>
    public RemoteCertificateValidationCallback? CertificateCheck { get; init; }
    /// <summary>Our chunk size (4096, as OBS uses: fewer headers than the default 128).</summary>
    public int ChunkSize { get; init; } = 4096;
    public Action<string>? Log { get; init; }
}

/// <summary>
/// An RTMP(S) publisher: TCP (or TLS for rtmps://), the plain handshake, then connect / releaseStream / FCPublish /
/// createStream / publish, as OBS does. After <see cref="ConnectAsync"/> returns the server is ready for
/// <see cref="SendVideo"/>, <see cref="SendAudio"/> and <see cref="SendMetadata"/> (FLV tag bodies, see <see cref="Flv"/>).
/// A background loop reads the server's messages: it answers pings, acknowledges what it has received and fails
/// <see cref="Completion"/> when the server closes the stream. Sends are synchronous and thread-safe; they block
/// while the network is full, which is how the caller sees that the upload can't keep up.
/// The stream key is never logged or put in an exception message.
/// </summary>
public sealed class RtmpPublisher : IAsyncDisposable
{
    private const int CsControl = 2, CsCommand = 3, CsAudio = 4, CsVideo = 6, CsData = 5;

    private readonly Socket _socket;
    private readonly Stream _stream;
    private readonly RtmpChunkWriter _writer;
    private readonly RtmpChunkReader _reader;
    private readonly object _writeGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<RtmpMessage> _commands = Channel.CreateUnbounded<RtmpMessage>();
    private readonly RtmpOptions _o;
    private Task _readLoop = Task.CompletedTask;
    private uint _streamId;
    private long _ackWindow = 2_500_000, _lastAck;
    private double _txn;
    private string _key = "";
    private volatile bool _closed;

    /// <summary>Ends (faulted with an <see cref="RtmpException"/>) when the server closes the stream or the connection drops.</summary>
    public Task Completion => _readLoop;
    public long BytesSent { get { lock (_writeGate) return _writer.BytesWritten; } }

    private RtmpPublisher(Socket socket, Stream stream, RtmpOptions o)
    {
        _socket = socket; _stream = stream; _o = o;
        _writer = new RtmpChunkWriter(stream);
        _reader = new RtmpChunkReader(stream);
    }

    public static async Task<RtmpPublisher> ConnectAsync(RtmpUrl url, string streamKey, RtmpOptions? options = null, CancellationToken ct = default)
    {
        var o = options ?? new RtmpOptions();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(o.Timeout);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, SendTimeout = (int)Math.Max(o.Timeout.TotalMilliseconds, 5000) };
        RtmpPublisher? p = null;
        try
        {
            try { await socket.ConnectAsync(url.Host, url.Port, timeout.Token); }
            catch (SocketException e) { throw new RtmpException($"Couldn't reach {url.Host} ({e.SocketErrorCode})", inner: e); }
            Stream stream = new NetworkStream(socket, ownsSocket: false);
            if (url.Secure)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false, o.CertificateCheck);
                try { await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = url.Host }, timeout.Token); }
                catch (Exception e) when (e is System.Security.Authentication.AuthenticationException or IOException)
                { throw new RtmpException($"Secure connection to {url.Host} failed", inner: e); }
                stream = tls;
            }
            p = new RtmpPublisher(socket, stream, o) { _key = streamKey };
            await Handshake(stream, timeout.Token);
            p._readLoop = Task.Run(() => p.ReadLoop());
            await p.Publish(url, streamKey, timeout.Token);
            return p;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (p is not null) await p.DisposeAsync(); else socket.Dispose();
            throw new RtmpException($"{url.Host} didn't answer in time");
        }
        catch
        {
            if (p is not null) await p.DisposeAsync(); else socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The plain (version 3) handshake: C0+C1 out, S0+S1 back, C2 echoes S1, then S2. The digest variant isn't needed:
    /// ingest servers accept the plain one, as OBS uses.
    /// </summary>
    public static async Task Handshake(Stream s, CancellationToken ct)
    {
        var c0c1 = new byte[1 + 1536];
        c0c1[0] = 3;
        RandomNumberGenerator.Fill(c0c1.AsSpan(9)); // time 0, zero 0, then random
        await s.WriteAsync(c0c1, ct);
        await s.FlushAsync(ct);
        var s0s1 = new byte[1 + 1536];
        await ReadExactly(s, s0s1, ct);
        if (s0s1[0] != 3) throw new RtmpException($"Not an RTMP server (version {s0s1[0]})");
        var c2 = s0s1.AsSpan(1).ToArray(); // echo S1: its time, then our time (0), then its random bytes
        BinaryPrimitives.WriteUInt32BigEndian(c2.AsSpan(4), 0);
        await s.WriteAsync(c2, ct);
        await s.FlushAsync(ct);
        await ReadExactly(s, new byte[1536], ct); // S2 (an echo of C1; servers vary, so not checked)
    }

    private static async Task ReadExactly(Stream s, byte[] buf, CancellationToken ct)
    {
        try { await s.ReadExactlyAsync(buf, ct); }
        catch (EndOfStreamException) { throw new RtmpException("The server closed the connection during the handshake"); }
    }

    private async Task Publish(RtmpUrl url, string key, CancellationToken ct)
    {
        lock (_writeGate) _writer.SetChunkSize(_o.ChunkSize);
        await Call("connect", ct, wait: true, ("app", url.App), ("type", "nonprivate"), ("flashVer", "FMLE/3.0 (compatible; Vexel)"),
            ("tcUrl", url.TcUrl), ("swfUrl", url.TcUrl));
        _ = Command("releaseStream", 0, null, key);
        _ = Command("FCPublish", 0, null, key);
        var created = await Call("createStream", ct, wait: true);
        _streamId = created.Count > 3 && created[3] is double id ? (uint)id : 1;
        CommandOn(_streamId, "publish", null, key, "live");
        // onStatus NetStream.Publish.Start (or an error, or Twitch simply hanging up on a wrong key).
        while (true)
        {
            var m = await NextCommand(ct, publishing: true);
            var v = Amf0.Decode(m.Payload);
            if (v.Count == 0 || v[0] is not "onStatus") continue;
            var (level, code, desc) = Status(v);
            _o.Log?.Invoke($"RTMP: {code}");
            if (code == "NetStream.Publish.Start") return;
            if (level == "error" || code.Contains("Failed") || code.Contains("BadName") || code.Contains("Rejected"))
                throw new RtmpException(Friendly(code, desc), keyProblem: code.Contains("BadName") || code.Contains("Rejected") || code.Contains("BadAuth"));
        }
    }

    private static (string level, string code, string desc) Status(List<object?> v)
    {
        var info = v.OfType<Dictionary<string, object?>>().LastOrDefault();
        string Get(string k) => info is not null && info.TryGetValue(k, out var x) && x is string s ? s : "";
        return (Get("level"), Get("code"), Get("description"));
    }

    private static string Friendly(string code, string desc) => code switch
    {
        _ when code.Contains("BadName") || code.Contains("BadAuth") || code.Contains("Rejected") => "The server didn't accept the stream key",
        _ when code.Contains("Connect.Rejected") => "The server refused the connection",
        _ => $"The server refused the stream ({(desc.Length > 0 && desc.Length < 120 ? desc : code)})",
    };

    // A command with a transaction id; with wait, the matching _result (its values) or an exception for _error.
    private async Task<List<object?>> Call(string name, CancellationToken ct, bool wait, params (string, object?)[] obj)
    {
        double txn = Command(name, 0, obj.Length > 0 ? obj.ToList() : null);
        if (!wait) return [];
        while (true)
        {
            var m = await NextCommand(ct, publishing: false);
            var v = Amf0.Decode(m.Payload);
            if (v.Count < 2 || v[1] is not double t || t != txn) continue;
            if (v[0] is "_result") return v;
            if (v[0] is "_error")
            {
                var (_, code, desc) = Status(v);
                throw new RtmpException(name == "connect" ? $"The server refused the connection ({(code.Length > 0 ? code : desc)})" : Friendly(code, desc));
            }
        }
    }

    private double Command(string name, uint streamId, object? obj, params object?[] args)
    {
        double txn = name is "connect" or "createStream" or "releaseStream" or "FCPublish" ? ++_txn : 0;
        var body = Amf0.Encode([name, txn, obj, .. args]);
        lock (_writeGate) { _writer.Write(CsCommand, new RtmpMessage(RtmpMessage.CommandAmf0, streamId, 0, body)); _stream.Flush(); }
        return txn;
    }

    private void CommandOn(uint streamId, string name, object? obj, params object?[] args)
    {
        var body = Amf0.Encode([name, 0.0, obj, .. args]);
        lock (_writeGate) { _writer.Write(8, new RtmpMessage(RtmpMessage.CommandAmf0, streamId, 0, body)); _stream.Flush(); }
    }

    private async Task<RtmpMessage> NextCommand(CancellationToken ct, bool publishing)
    {
        try { return await _commands.Reader.ReadAsync(ct); }
        catch (ChannelClosedException e)
        {
            // Twitch (and others) answer a wrong stream key by closing the connection, not with a status message.
            throw publishing
                ? new RtmpException("The server closed the connection: check the stream key", keyProblem: true, e.InnerException)
                : new RtmpException("The server closed the connection while starting", inner: e.InnerException);
        }
    }

    private async Task ReadLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var m = await _reader.ReadAsync(_cts.Token);
                OnMessage(m);
                if (_reader.BytesRead - _lastAck >= _ackWindow)
                {
                    _lastAck = _reader.BytesRead;
                    var p = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(p, (uint)_lastAck);
                    Control(RtmpMessage.Acknowledgement, p);
                }
            }
        }
        catch (Exception e) when (_closed || _cts.IsCancellationRequested) { _commands.Writer.TryComplete(e); }
        catch (Exception e)
        {
            _commands.Writer.TryComplete(e);
            throw e is RtmpException ? e : new RtmpException("The connection to the server dropped", inner: e);
        }
        _commands.Writer.TryComplete();
    }

    private void OnMessage(RtmpMessage m)
    {
        switch (m.Type)
        {
            case RtmpMessage.WindowAckSize when m.Payload.Length >= 4:
                _ackWindow = Math.Max(1, BinaryPrimitives.ReadUInt32BigEndian(m.Payload));
                break;
            case RtmpMessage.SetPeerBandwidth when m.Payload.Length >= 4:
                Control(RtmpMessage.WindowAckSize, m.Payload.AsSpan(0, 4).ToArray());
                break;
            case RtmpMessage.UserControl when m.Payload.Length >= 6 && BinaryPrimitives.ReadUInt16BigEndian(m.Payload) == 6:
                // Ping request: answer with a ping response carrying the same timestamp.
                var pong = new byte[6];
                BinaryPrimitives.WriteUInt16BigEndian(pong, 7);
                m.Payload.AsSpan(2, 4).CopyTo(pong.AsSpan(2));
                Control(RtmpMessage.UserControl, pong);
                break;
            case RtmpMessage.CommandAmf0 or RtmpMessage.DataAmf0:
                var v = Amf0.Decode(m.Payload);
                if (!_publishing) _commands.Writer.TryWrite(m);
                // Once publishing, an error status ends the stream (the queue isn't read any more).
                if (_publishing && v.Count > 0 && v[0] is "onStatus" && Status(v) is { level: "error" } err)
                    throw new RtmpException(Friendly(err.code, err.desc));
                break;
        }
    }

    private volatile bool _publishing;

    private void Control(byte type, byte[] payload)
    {
        if (_closed) return;
        try { lock (_writeGate) { _writer.Write(CsControl, new RtmpMessage(type, 0, 0, payload)); _stream.Flush(); } }
        catch (Exception) when (_closed) { }
    }

    /// <summary>Video tag body (see <see cref="Flv.AvcFrame"/>) at a timestamp in ms from the stream's start.</summary>
    public void SendVideo(byte[] body, uint timestampMs) => Send(CsVideo, RtmpMessage.Video, body, timestampMs);
    public void SendAudio(byte[] body, uint timestampMs) => Send(CsAudio, RtmpMessage.Audio, body, timestampMs);
    public void SendMetadata(byte[] body) => Send(CsData, RtmpMessage.DataAmf0, body, 0);

    private void Send(int csid, byte type, byte[] body, uint ts)
    {
        _publishing = true;
        if (_readLoop.IsFaulted) throw _readLoop.Exception!.InnerException ?? new RtmpException("The stream ended");
        try { lock (_writeGate) { _writer.Write(csid, new RtmpMessage(type, _streamId, ts, body)); } }
        catch (IOException e) { throw new RtmpException("The connection to the server dropped", inner: e); }
        catch (ObjectDisposedException e) { throw new RtmpException("The connection to the server closed", inner: e); }
    }

    /// <summary>Push buffered bytes out (TLS keeps a little back until flushed).</summary>
    public void Flush()
    {
        try { lock (_writeGate) _stream.Flush(); }
        catch (IOException e) { throw new RtmpException("The connection to the server dropped", inner: e); }
    }

    /// <summary>Ends the stream politely (FCUnpublish, deleteStream) and closes the connection.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        try
        {
            if (_streamId != 0 && !_readLoop.IsCompleted)
            {
                _ = Command("FCUnpublish", 0, null, _key);
                _ = Command("deleteStream", 0, null, (double)_streamId);
            }
        }
        catch { /* closing anyway */ }
        _closed = true;
        _cts.Cancel();
        try { _socket.Shutdown(SocketShutdown.Both); } catch { }
        try { _stream.Dispose(); } catch { }
        _socket.Dispose();
        try { await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
