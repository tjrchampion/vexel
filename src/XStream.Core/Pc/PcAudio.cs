using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XStream.Core.Pc;

/// <summary>
/// GameStream audio (UDP, port 48000): RTP with a 12-byte header (payload type 97) carrying one Opus packet each
/// (stereo, 48 kHz; a 2-channel "multistream" is plain Opus stereo). When the host encrypts audio, each payload is
/// AES-128-CBC with PKCS#7 padding under the launch key, IV = big-endian (rikeyid + RTP sequence) followed by 12 zero
/// bytes.
///
/// Every 4 audio packets are followed by 2 FEC packets (payload type 127): RTP header | u8 shard index (0-1) |
/// u8 payload type | u16 first sequence of the block | u32 first timestamp | u32 SSRC (big-endian) | Reed–Solomon
/// parity over the 4 payloads as sent (so encrypted, when encrypted).
/// </summary>
public static class PcAudioPacket
{
    public const int RtpHeaderSize = 12, FecHeaderSize = 12, DataShards = 4, ParityShards = 2;
    public const byte PayloadAudio = 97, PayloadFec = 127;

    public static byte[] Iv(int keyId, ushort seq)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(iv, unchecked((uint)keyId + seq));
        return iv;
    }

    public static byte[] Encrypt(byte[] key, int keyId, ushort seq, ReadOnlySpan<byte> opus)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(opus, Iv(keyId, seq), PaddingMode.PKCS7);
    }

    public static byte[]? Decrypt(Aes aes, int keyId, ushort seq, ReadOnlySpan<byte> data)
    {
        try { return aes.DecryptCbc(data, Iv(keyId, seq), PaddingMode.PKCS7); }
        catch (CryptographicException) { return null; }
    }

    public static byte[] Rtp(byte payloadType, ushort seq, uint ts, uint ssrc, ReadOnlySpan<byte> payload)
    {
        var p = new byte[RtpHeaderSize + payload.Length];
        p[0] = 0x80;
        p[1] = payloadType;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), seq);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), ts);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(8), ssrc);
        payload.CopyTo(p.AsSpan(RtpHeaderSize));
        return p;
    }

    /// <summary>Host side: the two FEC packets for four equal-length payloads starting at <paramref name="baseSeq"/>.</summary>
    public static byte[][] Fec(byte[][] payloads, ushort baseSeq, uint baseTs, uint ssrc, ushort fecSeq)
    {
        int len = payloads[0].Length;
        var shards = new byte[DataShards + ParityShards][];
        for (int i = 0; i < DataShards; i++) shards[i] = payloads[i];
        for (int j = 0; j < ParityShards; j++) shards[DataShards + j] = new byte[len];
        new ReedSolomon(DataShards, ParityShards).Encode(shards, 0, len);
        var o = new byte[ParityShards][];
        for (int j = 0; j < ParityShards; j++)
        {
            var body = new byte[FecHeaderSize + len];
            body[0] = (byte)j;
            body[1] = PayloadAudio;
            BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2), baseSeq);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), baseTs);
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8), ssrc);
            shards[DataShards + j].CopyTo(body, FecHeaderSize);
            o[j] = Rtp(PayloadFec, (ushort)(fecSeq + j), baseTs, ssrc, body);
        }
        return o;
    }
}

/// <summary>
/// Audio packets in, Opus packets (with their RTP sequence numbers) out: decrypts, and rebuilds a lost packet from its
/// block's FEC packets when the block has enough. Recovered packets come out late (the player conceals the gap first
/// and drops what arrives after it was needed, so this only helps when the queue has slack). One thread.
/// </summary>
public sealed class PcAudioReceiver : IDisposable
{
    private readonly Aes? _aes;
    private readonly int _keyId;
    private readonly Dictionary<ushort, byte[]> _recent = [];   // seq -> payload as sent (last 64)
    private readonly Queue<ushort> _order = new();
    private readonly Dictionary<ushort, byte[]?[]> _fec = [];   // block base seq -> parity shards
    private readonly HashSet<ushort> _delivered = [];
    private readonly Queue<ushort> _deliveredOrder = new();

    public Action<byte[], ushort>? Output { get; set; }
    public long Packets { get; private set; }
    public long Recovered { get; private set; }
    public long BadPackets { get; private set; }

    /// <param name="key">The launch key when the host encrypts audio, else null.</param>
    public PcAudioReceiver(byte[]? key, int keyId)
    {
        if (key is not null) { _aes = Aes.Create(); _aes.Key = key; }
        _keyId = keyId;
    }

    public void Add(ReadOnlySpan<byte> p)
    {
        if (p.Length < PcAudioPacket.RtpHeaderSize + 1) return;
        byte pt = (byte)(p[1] & 0x7F);
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(p[2..]);
        if (pt == PcAudioPacket.PayloadAudio)
        {
            Packets++;
            var payload = p[PcAudioPacket.RtpHeaderSize..].ToArray();
            Remember(seq, payload);
            Deliver(seq, payload);
        }
        else if (pt == PcAudioPacket.PayloadFec && p.Length > PcAudioPacket.RtpHeaderSize + PcAudioPacket.FecHeaderSize)
        {
            var f = p[PcAudioPacket.RtpHeaderSize..];
            int shard = f[0];
            if (shard >= PcAudioPacket.ParityShards) return;
            ushort baseSeq = BinaryPrimitives.ReadUInt16BigEndian(f[2..]);
            if (!_fec.TryGetValue(baseSeq, out var parity))
            {
                if (_fec.Count > 16) _fec.Remove(_fec.Keys.First());
                _fec[baseSeq] = parity = new byte[PcAudioPacket.ParityShards][];
            }
            parity[shard] = f[PcAudioPacket.FecHeaderSize..].ToArray();
            TryRecover(baseSeq, parity);
        }
    }

    private void Remember(ushort seq, byte[] payload)
    {
        if (_recent.TryAdd(seq, payload)) _order.Enqueue(seq);
        while (_order.Count > 64) _recent.Remove(_order.Dequeue());
        // A data packet may complete a block whose parity came first (reordering).
        ushort b = (ushort)(seq - seq % PcAudioPacket.DataShards);
        if (_fec.TryGetValue(b, out var parity)) TryRecover(b, parity);
    }

    private void TryRecover(ushort baseSeq, byte[]?[] parity)
    {
        var shards = new byte[]?[PcAudioPacket.DataShards + PcAudioPacket.ParityShards];
        int have = 0, missing = 0, len = -1;
        for (int i = 0; i < PcAudioPacket.DataShards; i++)
        {
            if (_recent.TryGetValue((ushort)(baseSeq + i), out var d)) { shards[i] = d; have++; }
            else missing++;
        }
        if (missing == 0) { _fec.Remove(baseSeq); return; }
        for (int j = 0; j < PcAudioPacket.ParityShards; j++) if (parity[j] is { } pj) { shards[PcAudioPacket.DataShards + j] = pj; have++; }
        if (have < PcAudioPacket.DataShards) return;
        // Every shard must be the same length (constant-bitrate audio); otherwise there's nothing to rebuild.
        foreach (var s in shards) if (s is not null) { if (len < 0) len = s.Length; else if (s.Length != len) return; }
        if (!new ReedSolomon(PcAudioPacket.DataShards, PcAudioPacket.ParityShards).Reconstruct(shards, 0, len, len)) return;
        _fec.Remove(baseSeq);
        for (int i = 0; i < PcAudioPacket.DataShards; i++)
        {
            ushort s = (ushort)(baseSeq + i);
            if (_recent.ContainsKey(s)) continue;
            Recovered++;
            Remember(s, shards[i]!);
            Deliver(s, shards[i]!);
        }
    }

    private void Deliver(ushort seq, byte[] payload)
    {
        if (!_delivered.Add(seq)) return;
        _deliveredOrder.Enqueue(seq);
        while (_deliveredOrder.Count > 128) _delivered.Remove(_deliveredOrder.Dequeue());
        byte[]? opus = _aes is null ? payload : PcAudioPacket.Decrypt(_aes, _keyId, seq, payload);
        if (opus is null || opus.Length == 0) { BadPackets++; return; }
        Output?.Invoke(opus, seq);
    }

    public void Dispose() => _aes?.Dispose();
}
