using System.Buffers.Binary;

namespace XStream.Core.Pc;

/// <summary>One whole video frame from the PC (Annex-B H.264).</summary>
public sealed record PcFrame(byte[] Data, uint FrameIndex, uint RtpTimestamp, bool Keyframe);

/// <summary>
/// GameStream video packets (UDP, port 47998). Each datagram:
///  - RTP header, 16 bytes: 0x90 | payload type | u16 sequence | u32 timestamp (90 kHz) | u32 SSRC | 4 reserved
///    (big-endian);
///  - video header, 16 bytes, little-endian: u32 stream packet index (&lt;&lt; 8) | u32 frame index | u8 flags
///    (1 picture data, 2 end of frame, 4 start of frame) | u8 reserved | u8 multi-FEC flags (0x10) |
///    u8 multi-FEC blocks (bits 4-5: this block, bits 6-7: last block) | u32 FEC info (bits 12-21: shard index in the
///    block, bits 22-31: data shards in the block, bits 4-11: FEC percentage);
///  - payload: packetSize bytes, the last data shard zero-padded. Parity shards carry Reed–Solomon parity over the
///    payloads (<see cref="ReedSolomon"/>), and the same headers with flags 0.
/// A frame's payload starts with an 8-byte header: 0x01 | 2 bytes | frame type (1 P, 2 IDR, 4 P with intra refresh,
/// 5 P after invalidation) | u16 LE length of the last packet's payload (0: unknown) | 2 bytes. Large frames are split
/// into up to four FEC blocks, each coded on its own.
/// </summary>
public static class PcVideoPacket
{
    public const int RtpHeaderSize = 16, VideoHeaderSize = 16, HeaderSize = RtpHeaderSize + VideoHeaderSize, FrameHeaderSize = 8;
    public const byte FlagPicture = 1, FlagEof = 2, FlagSof = 4;

    public readonly record struct Header(ushort Seq, uint Timestamp, uint FrameIndex, byte Flags, int Block, int LastBlock,
        int ShardIndex, int DataShards, int FecPercent);

    public static Header? Parse(ReadOnlySpan<byte> p)
    {
        if (p.Length < HeaderSize + 1) return null;
        var v = p[RtpHeaderSize..];
        uint fec = BinaryPrimitives.ReadUInt32LittleEndian(v[12..]);
        byte blocks = v[11];
        return new Header(BinaryPrimitives.ReadUInt16BigEndian(p[2..]), BinaryPrimitives.ReadUInt32BigEndian(p[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(v[4..]), v[8], (blocks >> 4) & 3, (blocks >> 6) & 3,
            (int)((fec >> 12) & 0x3FF), (int)(fec >> 22), (int)((fec >> 4) & 0xFF));
    }

    /// <summary>
    /// Host side (the fake host and tests): one frame as datagrams, data then parity for each block. Sequence numbers
    /// continue from <paramref name="seq"/>.
    /// </summary>
    public static List<byte[]> Packetize(byte[] annexB, uint frameIndex, bool keyframe, int packetSize, int fecPercent, ref ushort seq,
        ref uint streamPacketIndex, uint timestamp, int maxDataPerBlock = 0)
    {
        var payload = new byte[FrameHeaderSize + annexB.Length];
        payload[0] = 0x01;
        payload[3] = keyframe ? (byte)2 : (byte)1;
        annexB.CopyTo(payload, FrameHeaderSize);
        int shards = Math.Max(1, (payload.Length + packetSize - 1) / packetSize);
        int lastLen = payload.Length - (shards - 1) * packetSize;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), (ushort)lastLen);
        if (maxDataPerBlock <= 0) maxDataPerBlock = ReedSolomon.MaxShards * 100 / (100 + fecPercent);
        int blocks = Math.Min(4, (shards + maxDataPerBlock - 1) / maxDataPerBlock);
        if ((shards + blocks - 1) / blocks > maxDataPerBlock) throw new ArgumentException("Frame too big for four FEC blocks");
        var packets = new List<byte[]>();
        int shard = 0;
        for (int b = 0; b < blocks; b++)
        {
            int data = shards / blocks + (b < shards % blocks ? 1 : 0);
            int parity = ReedSolomon.ParityFor(data, fecPercent);
            var block = new byte[data + parity][];
            for (int i = 0; i < data + parity; i++)
            {
                var p = new byte[HeaderSize + packetSize];
                bool isData = i < data;
                if (isData)
                {
                    int off = (shard + i) * packetSize;
                    payload.AsSpan(off, Math.Min(packetSize, payload.Length - off)).CopyTo(p.AsSpan(HeaderSize));
                }
                byte flags = 0;
                if (isData)
                {
                    flags = FlagPicture;
                    if (shard + i == 0) flags |= FlagSof;
                    if (shard + i == shards - 1) flags |= FlagEof;
                }
                p[0] = 0x90;
                p[1] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), seq++);
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), timestamp);
                var v = p.AsSpan(RtpHeaderSize);
                BinaryPrimitives.WriteUInt32LittleEndian(v, streamPacketIndex++ << 8);
                BinaryPrimitives.WriteUInt32LittleEndian(v[4..], frameIndex);
                v[8] = flags;
                v[10] = 0x10;
                v[11] = (byte)((b << 4) | ((blocks - 1) << 6));
                BinaryPrimitives.WriteUInt32LittleEndian(v[12..], (uint)((i << 12) | (data << 22) | (fecPercent << 4)));
                block[i] = p;
            }
            if (parity > 0) new ReedSolomon(data, parity).Encode(block, HeaderSize, packetSize);
            packets.AddRange(block);
            shard += data;
        }
        return packets;
    }
}

/// <summary>
/// Puts video packets back together into frames: groups them by frame and FEC block, rebuilds lost data packets from
/// parity when enough arrived, strips the frame header and trailing padding, and hands frames on in order.
///
/// A frame that can't be completed by the time a later one is complete is lost: frames after it are held back until
/// the next keyframe (a clean freeze rather than smeared picture), and <see cref="TakeKeyframeRequest"/> tells the
/// session to ask the PC for one. Not thread-safe: one receive thread calls <see cref="Add"/>.
/// </summary>
public sealed class PcVideoAssembler
{
    private sealed class Block
    {
        public int Data, Parity, Length, Have;
        public byte[]?[] Shards = [];
        public bool Done;
    }
    private sealed class Pending
    {
        public readonly Block?[] Blocks = new Block?[4];
        public int LastBlock;
        public uint Timestamp;
        public double FirstMs;
    }

    private readonly SortedDictionary<uint, Pending> _frames = new();
    private bool _started;
    private uint _last;               // last frame handed on (or given up)
    private bool _waitForKey = true;
    private bool _keyRequest;

    public Action<PcFrame>? Output { get; set; }
    public long Packets { get; private set; }
    public long Recovered { get; private set; }
    public long FramesOut { get; private set; }
    public long FramesLost { get; private set; }
    public long Dropped { get; private set; }
    /// <summary>Frames waiting for missing pieces right now.</summary>
    public int Waiting => _frames.Count;

    /// <summary>True once after a loss: ask the PC for a keyframe.</summary>
    public bool TakeKeyframeRequest() { bool r = _keyRequest; _keyRequest = false; return r; }

    public void Add(ReadOnlySpan<byte> packet, double nowMs)
    {
        if (PcVideoPacket.Parse(packet) is not { } h || h.DataShards == 0 || h.ShardIndex >= ReedSolomon.MaxShards) return;
        Packets++;
        if (_started && (int)(h.FrameIndex - _last) <= 0) return; // late piece of a frame already handed on or given up
        if (!_frames.TryGetValue(h.FrameIndex, out var f))
        {
            // A runaway jump (host restarted its counter): start over.
            if (_started && (int)(h.FrameIndex - _last) > 10_000) { _frames.Clear(); _started = false; }
            _frames[h.FrameIndex] = f = new Pending { LastBlock = h.LastBlock, Timestamp = h.Timestamp, FirstMs = nowMs };
        }
        var b = f.Blocks[h.Block];
        if (b is null)
        {
            int parity = Math.Max(0, ReedSolomon.ParityFor(h.DataShards, h.FecPercent));
            if (h.DataShards + parity > ReedSolomon.MaxShards) return;
            f.Blocks[h.Block] = b = new Block { Data = h.DataShards, Parity = parity, Length = packet.Length, Shards = new byte[]?[h.DataShards + parity] };
        }
        if (b.Done || h.ShardIndex >= b.Shards.Length || b.Shards[h.ShardIndex] is not null || packet.Length != b.Length) return;
        b.Shards[h.ShardIndex] = packet.ToArray();
        b.Have++;
        if (b.Have >= b.Data)
        {
            int missing = 0;
            for (int i = 0; i < b.Data; i++) if (b.Shards[i] is null) missing++;
            if (missing > 0)
            {
                if (!new ReedSolomon(b.Data, b.Parity).Reconstruct(b.Shards, PcVideoPacket.HeaderSize, b.Length - PcVideoPacket.HeaderSize, b.Length)) return;
                Recovered += missing;
            }
            b.Done = true;
        }
        for (int i = 0; i <= f.LastBlock; i++) if (f.Blocks[i] is not { Done: true }) return;
        Complete(h.FrameIndex, f);
    }

    private void Complete(uint index, Pending f)
    {
        _frames.Remove(index);
        // Everything older that's still waiting can't be finished now.
        int lost = 0;
        foreach (var old in _frames.Keys.Where(k => (int)(k - index) < 0).ToList()) { _frames.Remove(old); lost++; }
        if (_started && index != _last + 1) lost = Math.Max(lost, (int)(index - _last - 1));
        _started = true;
        _last = index;

        var data = Join(f, out bool keyType);
        bool key = keyType || HasIdr(data);
        if (lost > 0)
        {
            FramesLost += lost;
            if (!key) { _waitForKey = true; _keyRequest = true; }
        }
        if (_waitForKey && !key) { Dropped++; _keyRequest = true; return; }
        _waitForKey = false;
        FramesOut++;
        Output?.Invoke(new PcFrame(data, index, f.Timestamp, key));
    }

    /// <summary>The frame's bytes: every data shard's payload in order, less the frame header and padding.</summary>
    private static byte[] Join(Pending f, out bool idrType)
    {
        int payload = 0;
        for (int bi = 0; bi <= f.LastBlock; bi++) payload += f.Blocks[bi]!.Data * (f.Blocks[bi]!.Length - PcVideoPacket.HeaderSize);
        var all = new byte[payload];
        int o = 0, lastSize = 0;
        for (int bi = 0; bi <= f.LastBlock; bi++)
        {
            var b = f.Blocks[bi]!;
            for (int i = 0; i < b.Data; i++)
            {
                lastSize = b.Length - PcVideoPacket.HeaderSize;
                b.Shards[i].AsSpan(PcVideoPacket.HeaderSize).CopyTo(all.AsSpan(o));
                o += lastSize;
            }
        }
        idrType = false;
        int start = 0, end = all.Length;
        if (all.Length >= PcVideoPacket.FrameHeaderSize && all[0] == 0x01)
        {
            idrType = all[3] == 2;
            int lastLen = BinaryPrimitives.ReadUInt16LittleEndian(all.AsSpan(4));
            if (lastLen > 0 && lastLen <= lastSize) end = all.Length - lastSize + lastLen;
            start = PcVideoPacket.FrameHeaderSize;
        }
        else
            // No length to trim by: drop the zero padding (H.264 allows trailing zeros, but they'd cost the decoder a scan).
            while (end > start + 1 && all[end - 1] == 0) end--;
        return all[start..end];
    }

    /// <summary>Whether an Annex-B frame holds an IDR slice or a sequence parameter set.</summary>
    public static bool HasIdr(ReadOnlySpan<byte> d)
    {
        for (int i = 0; i + 3 < d.Length; i++)
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
            {
                int t = d[i + 3] & 0x1F;
                if (t is 5 or 7) return true;
                i += 2;
            }
        return false;
    }
}
