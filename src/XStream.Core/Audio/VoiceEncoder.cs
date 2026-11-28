using Concentus.Enums;
using Concentus.Structs;

namespace XStream.Core.Audio;

/// <summary>
/// Opus for Play together voice: 48 kHz mono, 20 ms frames, tuned for speech, with in-band forward error correction
/// (each packet carries a rough copy of the one before, so a single lost packet is rebuilt from the next). The
/// microphone uses the same settings, so its frames can go to the console and to friends unchanged. This class is
/// for the places that make their own sound (the CLI test tone, tests).
/// </summary>
#pragma warning disable CS0618 // the managed encoder, as the microphone uses (the factory may pick a native one with other defaults)
public sealed class VoiceEncoder
{
    public const int SampleRate = 48_000, FrameSamples = SampleRate / 50;
    /// <summary>Speech at 32 kbps is clear; 24-32 kbps is the usual range for wideband voice.</summary>
    public const int DefaultBitrate = 32_000;

    private readonly OpusEncoder _enc;
    private readonly byte[] _out = new byte[1275];
    private readonly short[] _in = new short[FrameSamples];

    public VoiceEncoder(int bitrate = DefaultBitrate, int expectedLossPct = 10)
    {
        _enc = new OpusEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP)
        {
            Bitrate = bitrate,
            UseInbandFEC = true,
            // FEC is only added when the encoder expects loss: tell it some (it spends a little of the bitrate on it).
            PacketLossPercent = expectedLossPct,
            SignalType = OpusSignal.OPUS_SIGNAL_VOICE,
        };
    }

    /// <summary>One 20 ms frame (<see cref="FrameSamples"/> mono samples) to an Opus packet.</summary>
    public byte[] Encode(ReadOnlySpan<short> pcm)
    {
        if (pcm.Length != FrameSamples) throw new ArgumentException($"a voice frame is {FrameSamples} samples");
        pcm.CopyTo(_in);
        int n = _enc.Encode(_in, 0, FrameSamples, _out, 0, _out.Length);
        return n > 0 ? _out.AsSpan(0, n).ToArray() : [];
    }

    /// <summary>A test tone for one frame, carrying on from <paramref name="sample"/> (synthetic voice for tests and the CLI).</summary>
    public static void Tone(Span<short> pcm, ref long sample, double hz, double amplitude)
    {
        for (int i = 0; i < pcm.Length; i++, sample++)
            pcm[i] = (short)Math.Round(Math.Sin(sample * 2 * Math.PI * hz / SampleRate) * Math.Clamp(amplitude, 0, 1) * 32767);
    }

    /// <summary>Peak level of a frame, 0..1 (the same measure the microphone uses for "you're talking").</summary>
    public static float Peak(ReadOnlySpan<short> pcm)
    {
        int peak = 0;
        foreach (var s in pcm) peak = Math.Max(peak, Math.Abs((int)s));
        return Math.Min(1f, peak / 32768f);
    }
}
#pragma warning restore CS0618
