using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;

namespace XStream.Core.PlayStation;

/// <summary>A video access unit from the helper: Annex-B bytes, its time (µs since the stream began) and flags.</summary>
public sealed record PsVideoUnit(ulong TimeUs, uint Seq, bool Keyframe, bool Recovered, bool Hevc, int FramesLost, byte[] Data);

/// <summary>An Opus packet from the helper, with its time (µs since the stream began) and sequence number.</summary>
public sealed record PsAudioPacket(ulong TimeUs, uint Seq, byte[] Data);

/// <summary>A haptics packet from the helper (protocol 2): 3 kHz stereo 16-bit PCM (10 ms, left and right actuators), as the console sent it.</summary>
public sealed record PsHapticsPacket(ulong TimeUs, uint Seq, byte[] Pcm);

/// <summary>
/// The pipe protocol between Vexel and vexel-ps (docs/PS-HELPER-PROTOCOL.md): frames of
/// [u32 little-endian length][u8 kind][length - 1 bytes]. Control frames carry one JSON object with a "type";
/// video, audio and controller frames are binary. Vexel's own design, written for Vexel.
/// </summary>
public static class PsHelperProtocol
{
    /// <summary>2 added motion timestamps, haptics, the microphone and the DualSense intensity settings.</summary>
    public const int Version = 2;
    public const byte Control = 0x01, Video = 0x02, Audio = 0x03, Haptics = 0x04, PadKind = 0x10, Mic = 0x11;
    public const int MaxFrame = 16 * 1024 * 1024;
    public const int VideoHeader = 16, AudioHeader = 12, HapticsHeader = 12, MicHeader = 4, PadSize = 30, PadWithMotionSize = 54, PadWithTimestampSize = 62;
    public const byte PadMotion = 1, PadMotionTimestamp = 2;
    public const byte VideoKeyframe = 1, VideoRecovered = 2, VideoHevc = 4;

    /// <summary>One whole frame: length, kind, payload.</summary>
    public static byte[] Frame(byte kind, ReadOnlySpan<byte> payload)
    {
        var b = new byte[5 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)(payload.Length + 1));
        b[4] = kind;
        payload.CopyTo(b.AsSpan(5));
        return b;
    }

    public static byte[] ControlFrame(JsonObject message) => Frame(Control, Encoding.UTF8.GetBytes(message.ToJsonString()));

    /// <summary>A control message: { "type": type, ...fields }.</summary>
    public static JsonObject Message(string type, params (string key, JsonNode? value)[] fields)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in fields) if (v is not null) o[k] = v;
        return o;
    }

    /// <summary>Reads one frame, or null at the end of the stream. Throws <see cref="InvalidDataException"/> on a bad length.</summary>
    public static async Task<(byte kind, byte[] payload)?> ReadFrameAsync(Stream s, CancellationToken ct = default)
    {
        var head = new byte[5];
        if (!await ReadExactly(s, head.AsMemory(0, 4), ct)) return null;
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(head);
        if (len < 1 || len > MaxFrame) throw new InvalidDataException($"Frame length {len} is out of range.");
        if (!await ReadExactly(s, head.AsMemory(4, 1), ct)) return null;
        var payload = new byte[len - 1];
        if (!await ReadExactly(s, payload, ct)) return null;
        return (head[4], payload);
    }

    private static async Task<bool> ReadExactly(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        int got = 0;
        while (got < buf.Length)
        {
            int n = await s.ReadAsync(buf[got..], ct);
            if (n == 0) return false;
            got += n;
        }
        return true;
    }

    public static PsVideoUnit? ParseVideo(ReadOnlySpan<byte> p)
    {
        if (p.Length < VideoHeader) return null;
        byte f = p[12];
        return new PsVideoUnit(BinaryPrimitives.ReadUInt64LittleEndian(p), BinaryPrimitives.ReadUInt32LittleEndian(p[8..]),
            (f & VideoKeyframe) != 0, (f & VideoRecovered) != 0, (f & VideoHevc) != 0, BinaryPrimitives.ReadUInt16LittleEndian(p[14..]),
            p[VideoHeader..].ToArray());
    }

    public static PsAudioPacket? ParseAudio(ReadOnlySpan<byte> p) => p.Length < AudioHeader ? null
        : new PsAudioPacket(BinaryPrimitives.ReadUInt64LittleEndian(p), BinaryPrimitives.ReadUInt32LittleEndian(p[8..]), p[AudioHeader..].ToArray());

    public static PsHapticsPacket? ParseHaptics(ReadOnlySpan<byte> p) => p.Length < HapticsHeader ? null
        : new PsHapticsPacket(BinaryPrimitives.ReadUInt64LittleEndian(p), BinaryPrimitives.ReadUInt32LittleEndian(p[8..]), p[HapticsHeader..].ToArray());

    public static byte[] HapticsPayload(PsHapticsPacket h)
    {
        var b = new byte[HapticsHeader + h.Pcm.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(b, h.TimeUs);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), h.Seq);
        h.Pcm.CopyTo(b, HapticsHeader);
        return b;
    }

    /// <summary>A MIC frame's payload: sequence number (u32 LE) and one Opus packet (48 kHz stereo, 10 ms, 40 bytes).</summary>
    public static byte[] MicPayload(uint seq, ReadOnlySpan<byte> opus)
    {
        var b = new byte[MicHeader + opus.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(b, seq);
        opus.CopyTo(b.AsSpan(MicHeader));
        return b;
    }

    public static (uint Seq, byte[] Opus)? ParseMic(ReadOnlySpan<byte> p) =>
        p.Length < MicHeader ? null : (BinaryPrimitives.ReadUInt32LittleEndian(p), p[MicHeader..].ToArray());

    /// <summary>A video frame's payload (the C# fake helper and tests build these).</summary>
    public static byte[] VideoPayload(PsVideoUnit u)
    {
        var b = new byte[VideoHeader + u.Data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(b, u.TimeUs);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), u.Seq);
        b[12] = (byte)((u.Keyframe ? VideoKeyframe : 0) | (u.Recovered ? VideoRecovered : 0) | (u.Hevc ? VideoHevc : 0));
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(14), (ushort)Math.Clamp(u.FramesLost, 0, ushort.MaxValue));
        u.Data.CopyTo(b, VideoHeader);
        return b;
    }

    public static byte[] AudioPayload(PsAudioPacket a)
    {
        var b = new byte[AudioHeader + a.Data.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(b, a.TimeUs);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), a.Seq);
        a.Data.CopyTo(b, AudioHeader);
        return b;
    }

    /// <summary>
    /// A controller state as a PAD frame's payload (30 bytes): buttons (u32), sticks (4 × i16), L2, R2, two touch
    /// points (down flag, a spare byte, x and y as u16 over 0..65535), a flags byte (bit 0: motion follows, bit 1: its
    /// timestamp follows) and three spare bytes. Little-endian. With motion, 24 more bytes: gyro x, y, z (rad/s) and
    /// accel x, y, z (g) as f32; with its timestamp, 8 more: the sensor's time in µs (u64).
    /// </summary>
    public static byte[] Pad(in PsControllerState s)
    {
        var m = s.Motion;
        if (!m.Has) return Pad(s, null);
        var b = Pad(s, (m.GyroX, m.GyroY, m.GyroZ, m.AccelX, m.AccelY, m.AccelZ));
        if (m.TimestampUs == 0) return b;
        Array.Resize(ref b, PadWithTimestampSize);
        b[26] |= PadMotionTimestamp;
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(54), m.TimestampUs);
        return b;
    }

    public static byte[] Pad(in PsControllerState s, (float gx, float gy, float gz, float ax, float ay, float az)? motion)
    {
        var b = new byte[motion is null ? PadSize : PadWithMotionSize];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)s.Buttons);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(4), s.LeftX);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(6), s.LeftY);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(8), s.RightX);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(10), s.RightY);
        b[12] = s.L2; b[13] = s.R2;
        WriteTouch(b.AsSpan(14), s.Touch0);
        WriteTouch(b.AsSpan(20), s.Touch1);
        if (motion is { } m)
        {
            b[26] = PadMotion;
            float[] v = [m.gx, m.gy, m.gz, m.ax, m.ay, m.az];
            for (int i = 0; i < 6; i++) BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(30 + i * 4), v[i]);
        }
        return b;
    }

    private static void WriteTouch(Span<byte> b, PsTouch t)
    {
        b[0] = (byte)(t.Down ? 1 : 0);
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], t.Down ? t.X : (ushort)0);
        BinaryPrimitives.WriteUInt16LittleEndian(b[4..], t.Down ? t.Y : (ushort)0);
    }

    /// <summary>A PAD payload back to a state (the C# fake helper and tests).</summary>
    public static PsControllerState? ParsePad(ReadOnlySpan<byte> b)
    {
        if (b.Length < PadSize) return null;
        static PsTouch T(ReadOnlySpan<byte> t) => (t[0] & 1) != 0
            ? new PsTouch(true, BinaryPrimitives.ReadUInt16LittleEndian(t[2..]), BinaryPrimitives.ReadUInt16LittleEndian(t[4..])) : default;
        var motion = default(PsMotion);
        if ((b[26] & PadMotion) != 0 && b.Length >= PadWithMotionSize)
        {
            Span<float> f = stackalloc float[6];
            for (int i = 0; i < 6; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b[(30 + i * 4)..]);
            ulong ts = (b[26] & PadMotionTimestamp) != 0 && b.Length >= PadWithTimestampSize ? BinaryPrimitives.ReadUInt64LittleEndian(b[54..]) : 0;
            motion = new PsMotion(true, f[0], f[1], f[2], f[3], f[4], f[5], ts);
        }
        return new PsControllerState((PsButtons)BinaryPrimitives.ReadUInt32LittleEndian(b),
            BinaryPrimitives.ReadInt16LittleEndian(b[4..]), BinaryPrimitives.ReadInt16LittleEndian(b[6..]),
            BinaryPrimitives.ReadInt16LittleEndian(b[8..]), BinaryPrimitives.ReadInt16LittleEndian(b[10..]), b[12], b[13], T(b[14..]), T(b[20..]), motion);
    }

    /// <summary>The account ID as the protocol carries it (base64 of its 8 bytes), from either form a person types.</summary>
    public static string? AccountField(string? accountId) => PsAccountId.Normalize(accountId, out _);

    public static string ConsoleField(PsConsoleKind kind) => kind == PsConsoleKind.PS5 ? "ps5" : "ps4";
}
