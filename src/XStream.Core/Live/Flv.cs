using System.Buffers.Binary;
using XStream.Core.Video;

namespace XStream.Core.Live;

/// <summary>
/// FLV tag bodies, the payloads RTMP carries for audio (message type 8), video (9) and metadata (18): H.264 as AVC
/// (an AVCDecoderConfigurationRecord built from the SPS and PPS, then length-prefixed NAL units) and AAC-LC (its
/// AudioSpecificConfig, then raw AAC frames). Classic FLV, which every ingest server takes. <see cref="FileHeader"/>
/// and <see cref="Tag"/> wrap them as an .flv file too (tests, and `live-test --file`).
/// </summary>
public static class Flv
{
    public const byte AudioType = 8, VideoType = 9, ScriptType = 18;

    /// <summary>The SPS and PPS (without start codes) in an Annex B access unit, if it carries them.</summary>
    public static (byte[]? Sps, byte[]? Pps) ParameterSets(byte[] annexB)
    {
        byte[]? sps = null, pps = null;
        foreach (var n in Mp4Writer.Nals(annexB))
        {
            if (n.Length == 0) continue;
            int type = n.Span[0] & 0x1F;
            if (type == 7) sps ??= n.ToArray();
            else if (type == 8) pps ??= n.ToArray();
        }
        return (sps, pps);
    }

    /// <summary>Video tag body: the AVC sequence header (key frame, packet type 0, the decoder configuration record).</summary>
    public static byte[] AvcSequenceHeader(byte[] sps, byte[] pps)
    {
        if (sps.Length < 4) throw new ArgumentException("SPS too short");
        var o = new byte[5 + 11 + sps.Length + pps.Length];
        o[0] = 0x17; // key frame (1) << 4 | AVC (7)
        o[1] = 0;    // sequence header
        // composition time 0 (o[2..4])
        int i = 5;
        o[i++] = 1;            // configurationVersion
        o[i++] = sps[1];       // profile
        o[i++] = sps[2];       // profile compatibility
        o[i++] = sps[3];       // level
        o[i++] = 0xFF;         // 4-byte NAL lengths
        o[i++] = 0xE1;         // one SPS
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(i), (ushort)sps.Length); i += 2;
        sps.CopyTo(o, i); i += sps.Length;
        o[i++] = 1;            // one PPS
        BinaryPrimitives.WriteUInt16BigEndian(o.AsSpan(i), (ushort)pps.Length); i += 2;
        pps.CopyTo(o, i);
        return o;
    }

    /// <summary>
    /// Video tag body for one access unit: frame type, packet type 1, composition time (0: the console sends no
    /// B-frames) and the NAL units with 4-byte lengths. Parameter sets and access unit delimiters are left out (the
    /// sequence header carries them). Null when nothing is left.
    /// </summary>
    public static byte[]? AvcFrame(byte[] annexB, bool keyframe)
    {
        var nals = Mp4Writer.Nals(annexB).Where(n => n.Length > 0 && (n.Span[0] & 0x1F) is not (7 or 8 or 9)).ToList();
        if (nals.Count == 0) return null;
        var o = new byte[5 + nals.Sum(n => 4 + n.Length)];
        o[0] = (byte)(keyframe ? 0x17 : 0x27);
        o[1] = 1;
        int at = 5;
        foreach (var n in nals)
        {
            BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(at), (uint)n.Length);
            n.Span.CopyTo(o.AsSpan(at + 4));
            at += 4 + n.Length;
        }
        return o;
    }

    /// <summary>AudioSpecificConfig for AAC-LC (object type 2) at a sample rate and channel count.</summary>
    public static byte[] AacConfig(int sampleRate = 48_000, int channels = 2)
    {
        int index = Array.IndexOf(AacRates, sampleRate);
        if (index < 0) throw new ArgumentException($"No AAC rate index for {sampleRate} Hz");
        int v = (2 << 11) | (index << 7) | (channels << 3);
        return [(byte)(v >> 8), (byte)v];
    }

    private static readonly int[] AacRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    // Sound format AAC (10) << 4 | 44 kHz (3, always for AAC) << 2 | 16-bit (1) << 1 | stereo (1).
    private const byte AacHeader = 0xAF;

    /// <summary>Audio tag body: the AAC sequence header (packet type 0, the AudioSpecificConfig).</summary>
    public static byte[] AacSequenceHeader(byte[] config) => [AacHeader, 0, .. config];

    /// <summary>Audio tag body for one raw AAC frame (packet type 1).</summary>
    public static byte[] AacFrame(ReadOnlySpan<byte> raw)
    {
        var o = new byte[2 + raw.Length];
        o[0] = AacHeader; o[1] = 1;
        raw.CopyTo(o.AsSpan(2));
        return o;
    }

    /// <summary>The "@setDataFrame onMetaData" script body RTMP publishers send before the media.</summary>
    public static byte[] Metadata(int width, int height, double fps, double videoKbps, bool audio, bool forRtmp = true)
    {
        var meta = new List<(string, object?)>
        {
            ("width", (double)width), ("height", (double)height), ("framerate", fps),
            ("videocodecid", 7.0), ("videodatarate", videoKbps),
        };
        if (audio) meta.AddRange([("audiocodecid", 10.0), ("audiosamplerate", 48000.0), ("audiosamplesize", 16.0), ("stereo", true), ("audiodatarate", 160.0)]);
        meta.Add(("encoder", "Vexel"));
        return forRtmp ? Amf0.Encode("@setDataFrame", "onMetaData", meta) : Amf0.Encode("onMetaData", meta);
    }

    /// <summary>FLV file header (with audio and/or video) and the first PreviousTagSize (0).</summary>
    public static byte[] FileHeader(bool audio, bool video) =>
        [(byte)'F', (byte)'L', (byte)'V', 1, (byte)((audio ? 4 : 0) | (video ? 1 : 0)), 0, 0, 0, 9, 0, 0, 0, 0];

    /// <summary>A whole FLV file tag: 11-byte header, body, then its PreviousTagSize.</summary>
    public static byte[] Tag(byte type, uint timestampMs, ReadOnlySpan<byte> body)
    {
        var o = new byte[11 + body.Length + 4];
        o[0] = type;
        o[1] = (byte)(body.Length >> 16); o[2] = (byte)(body.Length >> 8); o[3] = (byte)body.Length;
        o[4] = (byte)(timestampMs >> 16); o[5] = (byte)(timestampMs >> 8); o[6] = (byte)timestampMs; o[7] = (byte)(timestampMs >> 24);
        // stream id 0 (o[8..10])
        body.CopyTo(o.AsSpan(11));
        BinaryPrimitives.WriteUInt32BigEndian(o.AsSpan(11 + body.Length), (uint)(11 + body.Length));
        return o;
    }
}
