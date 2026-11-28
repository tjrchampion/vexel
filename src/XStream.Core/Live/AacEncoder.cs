using System.Runtime.InteropServices;
using XStream.Core.Native;

namespace XStream.Core.Live;

/// <summary>
/// An AAC-LC encoder for the broadcast's sound: 48 kHz stereo 16-bit PCM in, raw AAC frames (1024 samples each) out.
/// Streaming sites take AAC in classic FLV everywhere; Opus only works with Enhanced RTMP on some of them. Both
/// encoders here come with the system or with what Vexel already ships, and neither is GPL:
/// macOS has one built in (AudioToolbox); on Windows it's FFmpeg's own AAC encoder (LGPL, part of libavcodec, added
/// to the minimal build by scripts/build-ffmpeg-windows.sh).
/// </summary>
public interface IAacEncoder : IDisposable
{
    string Name { get; }
    /// <summary>Samples of delay the encoder puts in front of the sound (its first frames are mostly silence).</summary>
    int PrimingSamples { get; }

    /// <summary>Encodes interleaved stereo PCM; adds every AAC frame that's ready to <paramref name="output"/>, in order.</summary>
    void Encode(ReadOnlySpan<short> interleaved, List<byte[]> output);

    /// <summary>The best encoder on this system, or null with the reason (the broadcast then goes out without sound).</summary>
    static IAacEncoder? Create(int bitrateKbps, out string why)
    {
        why = "";
        var errors = new List<string>();
        // XSTREAM_AAC=ffmpeg tries the FFmpeg encoder first (to test the Windows path on a Mac).
        if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("XSTREAM_AAC") is not "ffmpeg")
        {
            try { return new AudioToolboxAac(bitrateKbps); }
            catch (Exception e) { errors.Add("AudioToolbox: " + e.Message); }
        }
        try { return new FFmpegAac(bitrateKbps); }
        catch (Exception e) { errors.Add("FFmpeg: " + e.Message); } // no sound beats no stream
        why = string.Join("; ", errors);
        return null;
    }
}

/// <summary>macOS's own AAC encoder (AudioToolbox's AudioConverter), driven with AudioConverterFillComplexBuffer.</summary>
public sealed unsafe class AudioToolboxAac : IAacEncoder
{
    private const string Lib = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    private const uint LinearPcm = 0x6C70636D /* 'lpcm' */, Aac = 0x61616320 /* 'aac ' */;
    private const uint EncodeBitRate = 0x62726174 /* 'brat' */, PrimeInfo = 0x7072696D /* 'prim' */;
    private const int NoMoreInput = 0x6E6F6474; // our own "nodt": tells the converter to wait for more input

    [StructLayout(LayoutKind.Sequential)]
    private struct Asbd
    {
        public double SampleRate;
        public uint FormatId, FormatFlags, BytesPerPacket, FramesPerPacket, BytesPerFrame, ChannelsPerFrame, BitsPerChannel, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)] private struct AudioBuffer { public uint Channels; public uint ByteSize; public void* Data; }
    [StructLayout(LayoutKind.Sequential)] private struct AudioBufferList { public uint Count; public AudioBuffer Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct PacketDescription { public long StartOffset; public uint VariableFrames; public uint ByteSize; }
    [StructLayout(LayoutKind.Sequential)] private struct Prime { public uint Leading; public uint Trailing; }

    [DllImport(Lib)] private static extern int AudioConverterNew(in Asbd source, in Asbd dest, out IntPtr converter);
    [DllImport(Lib)] private static extern int AudioConverterDispose(IntPtr converter);
    [DllImport(Lib)] private static extern int AudioConverterSetProperty(IntPtr converter, uint id, uint size, void* data);
    [DllImport(Lib)] private static extern int AudioConverterGetProperty(IntPtr converter, uint id, ref uint size, void* data);
    [DllImport(Lib)] private static extern int AudioConverterFillComplexBuffer(IntPtr converter,
        delegate* unmanaged<IntPtr, uint*, AudioBufferList*, PacketDescription**, IntPtr, int> input, IntPtr user,
        uint* packets, AudioBufferList* output, PacketDescription* descriptions);

    private const int Channels = 2, FrameBytes = 4, PacketFrames = 1024;
    private IntPtr _conv;
    private GCHandle _self;
    // PCM waiting for the encoder, and the native copy handed to it (valid until the next callback, as it requires).
    private short[] _pending = new short[PacketFrames * Channels * 4];
    private int _pendingFrames;
    private readonly IntPtr _in = Marshal.AllocHGlobal(PacketFrames * FrameBytes);
    private readonly IntPtr _out = Marshal.AllocHGlobal(OutSize);
    private const int OutSize = 8192;

    public string Name => "AAC (macOS AudioToolbox)";
    public int PrimingSamples { get; }

    public AudioToolboxAac(int bitrateKbps)
    {
        var src = new Asbd
        {
            SampleRate = 48_000, FormatId = LinearPcm, FormatFlags = 4 | 8 /* signed integer, packed */,
            BytesPerPacket = FrameBytes, FramesPerPacket = 1, BytesPerFrame = FrameBytes, ChannelsPerFrame = Channels, BitsPerChannel = 16,
        };
        var dst = new Asbd { SampleRate = 48_000, FormatId = Aac, FormatFlags = 2 /* AAC-LC */, FramesPerPacket = PacketFrames, ChannelsPerFrame = Channels };
        int st = AudioConverterNew(src, dst, out _conv);
        if (st != 0 || _conv == IntPtr.Zero) throw new InvalidOperationException($"AudioConverterNew failed ({st})");
        uint rate = (uint)Math.Clamp(bitrateKbps, 64, 320) * 1000;
        AudioConverterSetProperty(_conv, EncodeBitRate, 4, &rate); // falls back to the encoder's default if refused
        Prime prime = default;
        uint size = (uint)sizeof(Prime);
        PrimingSamples = AudioConverterGetProperty(_conv, PrimeInfo, ref size, &prime) == 0 && prime.Leading > 0 ? (int)prime.Leading : 2112;
        _self = GCHandle.Alloc(this);
    }

    public void Encode(ReadOnlySpan<short> interleaved, List<byte[]> output)
    {
        int frames = interleaved.Length / Channels;
        if (_pending.Length < (_pendingFrames + frames) * Channels) Array.Resize(ref _pending, (_pendingFrames + frames) * Channels * 2);
        interleaved[..(frames * Channels)].CopyTo(_pending.AsSpan(_pendingFrames * Channels));
        _pendingFrames += frames;
        while (_pendingFrames >= PacketFrames)
        {
            var list = new AudioBufferList { Count = 1, Buffer = new AudioBuffer { Channels = Channels, ByteSize = OutSize, Data = (void*)_out } };
            PacketDescription desc;
            uint packets = 1;
            int st = AudioConverterFillComplexBuffer(_conv, &Input, GCHandle.ToIntPtr(_self), &packets, &list, &desc);
            if (packets == 0 || (st != 0 && st != NoMoreInput)) break;
            output.Add(new ReadOnlySpan<byte>((void*)_out, (int)list.Buffer.ByteSize).ToArray());
        }
    }

    [UnmanagedCallersOnly]
    private static int Input(IntPtr conv, uint* packets, AudioBufferList* data, PacketDescription** desc, IntPtr user)
    {
        var self = (AudioToolboxAac)GCHandle.FromIntPtr(user).Target!;
        int n = Math.Min(self._pendingFrames, Math.Min((int)*packets, PacketFrames));
        if (n == 0 || *packets == 0) { *packets = 0; return NoMoreInput; }
        fixed (short* src = self._pending) Buffer.MemoryCopy(src, (void*)self._in, PacketFrames * FrameBytes, n * FrameBytes);
        self._pending.AsSpan(n * Channels, (self._pendingFrames - n) * Channels).CopyTo(self._pending);
        self._pendingFrames -= n;
        data->Count = 1;
        data->Buffer.Channels = Channels;
        data->Buffer.ByteSize = (uint)(n * FrameBytes);
        data->Buffer.Data = (void*)self._in;
        if (desc is not null) *desc = null;
        *packets = (uint)n;
        return 0;
    }

    public void Dispose()
    {
        if (_conv != IntPtr.Zero) { AudioConverterDispose(_conv); _conv = IntPtr.Zero; }
        if (_self.IsAllocated) _self.Free();
        Marshal.FreeHGlobal(_in);
        Marshal.FreeHGlobal(_out);
    }
}

/// <summary>
/// FFmpeg's native AAC encoder ("aac", LGPL) through the libavcodec Vexel already loads on Windows. Codec options go
/// through the AVOption API where they have one; the sample format and the audio frame's layout fields are set by
/// offset, checked for FFmpeg 9 (libavcodec 63, libavutil 61: what Vexel ships) and refused for other versions rather
/// than guessed.
/// </summary>
public sealed unsafe class FFmpegAac : IAacEncoder
{
    private const string Codec = "avcodec", Util = "avutil";
    [DllImport(Codec)] private static extern IntPtr avcodec_find_encoder_by_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Codec)] private static extern IntPtr avcodec_alloc_context3(IntPtr codec);
    [DllImport(Codec)] private static extern int avcodec_open2(IntPtr ctx, IntPtr codec, IntPtr options);
    [DllImport(Codec)] private static extern void avcodec_free_context(ref IntPtr ctx);
    [DllImport(Codec)] private static extern int avcodec_send_frame(IntPtr ctx, IntPtr frame);
    [DllImport(Codec)] private static extern int avcodec_receive_packet(IntPtr ctx, IntPtr pkt);
    [DllImport(Codec)] private static extern IntPtr av_packet_alloc();
    [DllImport(Codec)] private static extern void av_packet_free(ref IntPtr pkt);
    [DllImport(Codec)] private static extern void av_packet_unref(IntPtr pkt);
    [DllImport(Util)] private static extern uint avutil_version();
    [DllImport(Codec)] private static extern uint avcodec_version();
    [DllImport(Util)] private static extern IntPtr av_frame_alloc();
    [DllImport(Util)] private static extern void av_frame_free(ref IntPtr frame);
    [DllImport(Util)] private static extern int av_frame_get_buffer(IntPtr frame, int align);
    [DllImport(Util)] private static extern int av_frame_make_writable(IntPtr frame);
    [DllImport(Util)] private static extern void av_channel_layout_default(IntPtr layout, int channels);
    [DllImport(Util)] private static extern int av_opt_set(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string val, int flags);

    // AVFrame fields: nb_samples, format and the data pointers have been fixed for many releases; ch_layout and
    // sample_rate per libavutil major version (fields are only ever appended within one).
    private static readonly Dictionary<uint, (int chLayout, int sampleRate)> FrameOffsets = new() { [61] = (384, 180) };
    // AVCodecContext.sample_fmt per libavcodec major version (it has no AVOption).
    private static readonly Dictionary<uint, int> SampleFmtOffset = new() { [63] = 348 };
    private const int NbSamples = 112, Format = 116, Pts = 136, SampleFmtFltp = 8, PacketFrames = 1024;

    private IntPtr _ctx, _frame, _pkt;
    private readonly float[] _left = new float[PacketFrames], _right = new float[PacketFrames];
    private int _have;
    private long _pts;

    public string Name => "AAC (FFmpeg)";
    public int PrimingSamples => 1024; // the native encoder's initial padding

    public FFmpegAac(int bitrateKbps)
    {
        NativeLibs.Ensure();
        uint major = avutil_version() >> 16;
        uint codecMajor = avcodec_version() >> 16;
        if (!FrameOffsets.TryGetValue(major, out var off) || !SampleFmtOffset.TryGetValue(codecMajor, out int fmtAt))
            throw new InvalidOperationException($"libavutil {major} / libavcodec {codecMajor} isn't supported (needs FFmpeg 9)");
        XStream.Core.Video.FF.av_log_set_level(16); // errors only (as the decoder does), not the encoder's statistics
        var codec = avcodec_find_encoder_by_name("aac");
        if (codec == IntPtr.Zero) throw new InvalidOperationException("this FFmpeg has no AAC encoder");
        _ctx = avcodec_alloc_context3(codec);
        Set("b", (Math.Clamp(bitrateKbps, 64, 320) * 1000).ToString());
        Set("ar", "48000");
        Set("ch_layout", "stereo");
        Set("time_base", "1/48000");
        *(int*)((byte*)_ctx + fmtAt) = SampleFmtFltp;
        int st = avcodec_open2(_ctx, codec, IntPtr.Zero);
        if (st < 0) { avcodec_free_context(ref _ctx); throw new InvalidOperationException($"avcodec_open2 failed ({st})"); }
        _frame = av_frame_alloc();
        *(int*)((byte*)_frame + NbSamples) = PacketFrames;
        *(int*)((byte*)_frame + Format) = SampleFmtFltp;
        *(int*)((byte*)_frame + off.sampleRate) = 48_000;
        av_channel_layout_default(_frame + off.chLayout, 2);
        if (av_frame_get_buffer(_frame, 0) < 0) { Dispose(); throw new InvalidOperationException("av_frame_get_buffer failed"); }
        _pkt = av_packet_alloc();
    }

    private void Set(string name, string value)
    {
        int st = av_opt_set(_ctx, name, value, 0);
        if (st < 0) { avcodec_free_context(ref _ctx); throw new InvalidOperationException($"AAC option {name} refused ({st})"); }
    }

    public void Encode(ReadOnlySpan<short> interleaved, List<byte[]> output)
    {
        for (int i = 0; i + 1 < interleaved.Length; i += 2)
        {
            _left[_have] = interleaved[i] / 32768f;
            _right[_have] = interleaved[i + 1] / 32768f;
            if (++_have < PacketFrames) continue;
            _have = 0;
            if (av_frame_make_writable(_frame) < 0) continue;
            byte** data = (byte**)_frame;
            _left.AsSpan().CopyTo(new Span<float>(data[0], PacketFrames));
            _right.AsSpan().CopyTo(new Span<float>(data[1], PacketFrames));
            *(long*)((byte*)_frame + Pts) = _pts;
            _pts += PacketFrames;
            if (avcodec_send_frame(_ctx, _frame) < 0) continue;
            while (avcodec_receive_packet(_ctx, _pkt) == 0)
            {
                byte* d = *(byte**)((byte*)_pkt + 24);
                int size = *(int*)((byte*)_pkt + 32);
                output.Add(new ReadOnlySpan<byte>(d, size).ToArray());
                av_packet_unref(_pkt);
            }
        }
    }

    public void Dispose()
    {
        if (_pkt != IntPtr.Zero) av_packet_free(ref _pkt);
        if (_frame != IntPtr.Zero) av_frame_free(ref _frame);
        if (_ctx != IntPtr.Zero) avcodec_free_context(ref _ctx);
    }
}
