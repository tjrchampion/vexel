using Concentus.Enums;
using Concentus.Structs;

namespace XStream.Core.PlayStation;

/// <summary>
/// The microphone for a PlayStation: Remote Play takes Opus at 48 kHz stereo in 10 ms packets of exactly 40 bytes
/// (32 kbps, constant bitrate, low-delay mode), so Vexel's 20 ms mono microphone frames are made into two of those.
/// Vexel's own encoder (Concentus, MIT); the helper only forwards the packets (docs/PS-HELPER-PROTOCOL.md, MIC).
/// </summary>
#pragma warning disable CS0618 // the managed encoder, as the microphone uses
public sealed class PsMicEncoder
{
    public const int SampleRate = 48_000, Channels = 2, PacketSamples = 480, PacketBytes = 40, Bitrate = PacketBytes * 8 * 100;

    private readonly OpusEncoder _enc = new(SampleRate, Channels, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY)
    {
        Bitrate = Bitrate,
        UseVBR = false,
    };
    private readonly short[] _stereo = new short[PacketSamples * Channels];
    private readonly byte[] _out = new byte[PacketBytes];
    private readonly List<short> _carry = [];

    /// <summary>Mono samples at 48 kHz (any length) to as many 40-byte packets as they fill; the rest waits for the next call.</summary>
    public List<byte[]> Encode(ReadOnlySpan<short> mono)
    {
        var packets = new List<byte[]>();
        foreach (var v in mono) _carry.Add(v);
        int at = 0;
        while (_carry.Count - at >= PacketSamples)
        {
            for (int i = 0; i < PacketSamples; i++) _stereo[i * 2] = _stereo[i * 2 + 1] = _carry[at + i];
            at += PacketSamples;
            int n = _enc.Encode(_stereo, 0, PacketSamples, _out, 0, PacketBytes);
            if (n > 0) packets.Add(_out.AsSpan(0, n).ToArray());
        }
        _carry.RemoveRange(0, at);
        return packets;
    }
}
#pragma warning restore CS0618
