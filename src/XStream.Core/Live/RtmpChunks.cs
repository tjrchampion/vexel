using System.Buffers.Binary;

namespace XStream.Core.Live;

/// <summary>One RTMP message: its type, which stream it belongs to, its timestamp (ms) and payload.</summary>
public sealed record RtmpMessage(byte Type, uint StreamId, uint Timestamp, byte[] Payload)
{
    public const byte SetChunkSize = 1, Abort = 2, Acknowledgement = 3, UserControl = 4, WindowAckSize = 5, SetPeerBandwidth = 6,
        Audio = 8, Video = 9, DataAmf0 = 18, CommandAmf0 = 20;
}

/// <summary>
/// Splits messages into RTMP chunks. Every message starts with a full (type 0) header and continues in type 3
/// chunks; that costs a few bytes per frame and keeps the writer stateless and easy to check. Timestamps from
/// 0xFFFFFF up go in the extended field, repeated on every continuation chunk as the spec (and FFmpeg) expect.
/// Not thread-safe: the caller serialises writes.
/// </summary>
public sealed class RtmpChunkWriter(Stream output)
{
    /// <summary>Largest chunk body we send (raise it with a Set Chunk Size message first, see <see cref="SetChunkSize"/>).</summary>
    public int ChunkSize { get; private set; } = 128;
    /// <summary>Bytes written so far.</summary>
    public long BytesWritten { get; private set; }

    private byte[] _buf = new byte[64 * 1024];

    /// <summary>Tell the other side our chunk size and use it from the next message.</summary>
    public void SetChunkSize(int size)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(p, (uint)size & 0x7FFFFFFF);
        Write(2, new RtmpMessage(RtmpMessage.SetChunkSize, 0, 0, p));
        ChunkSize = size;
    }

    /// <summary>The chunked bytes of a message on chunk stream <paramref name="csid"/> (2-65599), written to the output in one go.</summary>
    public void Write(int csid, RtmpMessage m)
    {
        int len = Encode(csid, m, ChunkSize, ref _buf);
        output.Write(_buf, 0, len);
        BytesWritten += len;
    }

    /// <summary>Encodes into <paramref name="buf"/> (grown if needed); returns the byte count. Static so tests can check the layout.</summary>
    public static int Encode(int csid, RtmpMessage m, int chunkSize, ref byte[] buf)
    {
        if (csid < 2 || csid > 65599) throw new ArgumentOutOfRangeException(nameof(csid));
        int basic = csid < 64 ? 1 : csid < 320 ? 2 : 3;
        bool ext = m.Timestamp >= 0xFFFFFF;
        int chunks = Math.Max(1, (m.Payload.Length + chunkSize - 1) / chunkSize);
        int size = basic + 11 + (ext ? 4 : 0) + (chunks - 1) * (basic + (ext ? 4 : 0)) + m.Payload.Length;
        if (buf.Length < size) buf = new byte[Math.Max(size, buf.Length * 2)];
        int at = 0;
        for (int c = 0; c < chunks; c++)
        {
            at += BasicHeader(buf.AsSpan(at), c == 0 ? 0 : 3, csid);
            if (c == 0)
            {
                uint ts = ext ? 0xFFFFFF : m.Timestamp;
                buf[at++] = (byte)(ts >> 16); buf[at++] = (byte)(ts >> 8); buf[at++] = (byte)ts;
                int len = m.Payload.Length;
                buf[at++] = (byte)(len >> 16); buf[at++] = (byte)(len >> 8); buf[at++] = (byte)len;
                buf[at++] = m.Type;
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(at), m.StreamId); at += 4; // the one little-endian field
            }
            if (ext) { BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(at), m.Timestamp); at += 4; }
            int from = c * chunkSize, n = Math.Min(chunkSize, m.Payload.Length - from);
            m.Payload.AsSpan(from, n).CopyTo(buf.AsSpan(at)); at += n;
        }
        return at;
    }

    private static int BasicHeader(Span<byte> b, int fmt, int csid)
    {
        if (csid < 64) { b[0] = (byte)((fmt << 6) | csid); return 1; }
        if (csid < 320) { b[0] = (byte)(fmt << 6); b[1] = (byte)(csid - 64); return 2; }
        b[0] = (byte)((fmt << 6) | 1); b[1] = (byte)((csid - 64) & 0xFF); b[2] = (byte)((csid - 64) >> 8); return 3;
    }
}

/// <summary>
/// Reassembles RTMP messages from chunks of every header type (0-3), as a server sends them, including its Set
/// Chunk Size and extended timestamps. Reads from a stream; <see cref="BytesRead"/> drives our acknowledgements.
/// </summary>
public sealed class RtmpChunkReader(Stream input)
{
    private sealed class ChunkStream
    {
        public uint Timestamp, Delta, Length, StreamId;
        public byte Type;
        public bool Extended;
        public byte[]? Partial;
        public int Have;
    }

    private readonly Dictionary<int, ChunkStream> _streams = [];
    private readonly byte[] _hdr = new byte[16];
    public int ChunkSize { get; private set; } = 128;
    public long BytesRead { get; private set; }
    /// <summary>Largest message accepted (a bad or hostile server can't make us allocate gigabytes).</summary>
    public int MaxMessage { get; init; } = 16 * 1024 * 1024;

    /// <summary>The next whole message (protocol control ones included: Set Chunk Size is applied here as well).</summary>
    public async Task<RtmpMessage> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            await Fill(_hdr, 1, ct);
            int fmt = _hdr[0] >> 6, csid = _hdr[0] & 0x3F;
            if (csid == 0) { await Fill(_hdr, 1, ct); csid = 64 + _hdr[0]; }
            else if (csid == 1) { await Fill(_hdr, 2, ct); csid = 64 + _hdr[0] + (_hdr[1] << 8); }
            if (!_streams.TryGetValue(csid, out var cs))
            {
                if (fmt != 0) throw new InvalidDataException($"RTMP: chunk stream {csid} starts without a full header");
                _streams[csid] = cs = new ChunkStream();
            }
            int hlen = fmt switch { 0 => 11, 1 => 7, 2 => 3, _ => 0 };
            if (hlen > 0) await Fill(_hdr, hlen, ct);
            bool newMessage = cs.Partial is null;
            if (fmt <= 2)
            {
                uint ts = (uint)(_hdr[0] << 16 | _hdr[1] << 8 | _hdr[2]);
                cs.Extended = ts == 0xFFFFFF;
                if (fmt <= 1)
                {
                    cs.Length = (uint)(_hdr[3] << 16 | _hdr[4] << 8 | _hdr[5]);
                    cs.Type = _hdr[6];
                }
                if (fmt == 0) cs.StreamId = BinaryPrimitives.ReadUInt32LittleEndian(_hdr.AsSpan(7));
                if (cs.Extended) { await Fill(_hdr, 4, ct); ts = BinaryPrimitives.ReadUInt32BigEndian(_hdr); }
                if (fmt == 0) { cs.Timestamp = ts; cs.Delta = 0; }
                else { cs.Delta = ts; cs.Timestamp += ts; }
            }
            else
            {
                if (cs.Extended) await Fill(_hdr, 4, ct); // repeated extended timestamp
                if (newMessage) cs.Timestamp += cs.Delta;  // a type 3 that starts a message reuses the last delta
            }
            if (cs.Length > MaxMessage) throw new InvalidDataException($"RTMP: message of {cs.Length} bytes is too large");
            if (newMessage) { cs.Partial = new byte[cs.Length]; cs.Have = 0; }
            int n = Math.Min(ChunkSize, (int)cs.Length - cs.Have);
            await Fill(cs.Partial!, n, ct, cs.Have);
            cs.Have += n;
            if (cs.Have < cs.Length) continue;
            var m = new RtmpMessage(cs.Type, cs.StreamId, cs.Timestamp, cs.Partial!);
            cs.Partial = null;
            if (m.Type == RtmpMessage.SetChunkSize && m.Payload.Length >= 4)
                ChunkSize = Math.Clamp((int)(BinaryPrimitives.ReadUInt32BigEndian(m.Payload) & 0x7FFFFFFF), 1, 16 * 1024 * 1024);
            return m;
        }
    }

    private async Task Fill(byte[] buf, int count, CancellationToken ct, int offset = 0)
    {
        int got = 0;
        while (got < count)
        {
            int n = await input.ReadAsync(buf.AsMemory(offset + got, count - got), ct);
            if (n == 0) throw new EndOfStreamException("The server closed the connection");
            got += n;
        }
        BytesRead += count;
    }
}
