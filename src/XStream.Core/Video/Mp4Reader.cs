using System.Buffers.Binary;
using System.Text;

namespace XStream.Core.Video;

/// <summary>Where one sample sits in an MP4 file, and its time in ms from the track's start.</summary>
public readonly record struct Mp4Sample(long Offset, int Size, double AtMs, double DurationMs, bool Keyframe);

/// <summary>
/// Reads back the MP4 files <see cref="Mp4Writer"/> makes (and most other plain, non-fragmented MP4s with one H.264
/// video track and an optional Opus audio track): the sample tables only, the samples themselves on demand, so
/// opening a long clip is quick. Not thread-safe: one reader per thread.
/// </summary>
public sealed class Mp4Reader : IDisposable
{
    private readonly Stream _file;
    private readonly bool _own;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public byte[] Sps { get; private set; } = [];
    public byte[] Pps { get; private set; } = [];
    public List<Mp4Sample> Video { get; } = [];
    public List<Mp4Sample> Audio { get; } = [];
    /// <summary>The video's length (its last frame included).</summary>
    public double DurationMs => Video.Count == 0 ? 0 : Video[^1].AtMs + Video[^1].DurationMs;
    public H264Format? Format => Sps.Length > 0 ? H264Format.Parse(Sps) : null;

    private Mp4Reader(Stream file, bool own)
    {
        _file = file;
        _own = own;
    }

    public static Mp4Reader Open(string path) =>
        Open(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), own: true);

    public static Mp4Reader Open(Stream stream, bool own = false)
    {
        var r = new Mp4Reader(stream, own);
        try { r.Parse(); }
        catch { if (own) stream.Dispose(); throw; }
        if (r.Video.Count == 0 || r.Sps.Length == 0 || r.Pps.Length == 0) { r.Dispose(); throw new InvalidDataException("No H.264 video in this file."); }
        return r;
    }

    /// <summary>One video frame as Annex B, with the SPS and PPS in front of each keyframe (as the console sends them).</summary>
    public byte[] ReadVideo(int index)
    {
        var s = Video[index];
        var avcc = ReadAt(s.Offset, s.Size);
        using var o = new MemoryStream(s.Size + (s.Keyframe ? Sps.Length + Pps.Length + 8 : 0) + 16);
        if (s.Keyframe) { StartCode(o); o.Write(Sps); StartCode(o); o.Write(Pps); }
        for (int at = 0; at + 4 <= avcc.Length;)
        {
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(avcc.AsSpan(at));
            at += 4;
            if (len <= 0 || at + len > avcc.Length) break;
            StartCode(o);
            o.Write(avcc, at, len);
            at += len;
        }
        return o.ToArray();
    }

    public byte[] ReadAudio(int index) => ReadAt(Audio[index].Offset, Audio[index].Size);

    /// <summary>A video frame and the audio up to the next frame, for <see cref="Mp4Writer"/> (times as in the file).</summary>
    public ClipFrame VideoFrame(int index) => new(ReadVideo(index), Video[index].AtMs, Video[index].Keyframe);
    public ClipAudio AudioPacket(int index) => new(ReadAudio(index), Audio[index].AtMs);

    private static void StartCode(Stream o) { o.WriteByte(0); o.WriteByte(0); o.WriteByte(0); o.WriteByte(1); }

    private byte[] ReadAt(long offset, int size)
    {
        var b = new byte[size];
        _file.Position = offset;
        _file.ReadExactly(b);
        return b;
    }

    public void Dispose() { if (_own) _file.Dispose(); }

    // ---- Parsing ----

    private void Parse()
    {
        long pos = 0, end = _file.Length;
        while (pos + 8 <= end)
        {
            var (type, start, size) = Header(pos, end);
            if (type == "moov") { ParseMoov(start, pos + size); return; }
            pos += size;
        }
        throw new InvalidDataException("Not an MP4 file (no moov box).");
    }

    /// <summary>The box at <paramref name="pos"/>: its type, where its body starts and its whole size.</summary>
    private (string Type, long Body, long Size) Header(long pos, long limit)
    {
        var h = ReadAt(pos, 8);
        long size = BinaryPrimitives.ReadUInt32BigEndian(h);
        string type = Encoding.ASCII.GetString(h, 4, 4);
        long body = pos + 8;
        if (size == 1) { size = BinaryPrimitives.ReadInt64BigEndian(ReadAt(pos + 8, 8)); body += 8; }
        else if (size == 0) size = limit - pos;
        if (size < body - pos || pos + size > limit) throw new InvalidDataException($"Damaged MP4 box '{type}'.");
        return (type, body, size);
    }

    private IEnumerable<(string Type, long Body, long End)> Children(long from, long to)
    {
        for (long pos = from; pos + 8 <= to;)
        {
            var (type, body, size) = Header(pos, to);
            yield return (type, body, pos + size);
            pos += size;
        }
    }

    private void ParseMoov(long from, long to)
    {
        foreach (var (type, body, end) in Children(from, to))
            if (type == "trak") ParseTrak(body, end);
    }

    private void ParseTrak(long from, long to)
    {
        var mdia = Children(from, to).FirstOrDefault(c => c.Type == "mdia");
        if (mdia.Type is null) return;
        string handler = "";
        uint scale = 0;
        (long Body, long End) stbl = default;
        foreach (var (type, body, end) in Children(mdia.Body, mdia.End))
        {
            if (type == "hdlr") handler = Encoding.ASCII.GetString(ReadAt(body + 8, 4));
            else if (type == "mdhd")
            {
                var b = ReadAt(body, (int)Math.Min(32, end - body));
                scale = b[0] == 1 ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(20)) : BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(12));
            }
            else if (type == "minf")
            {
                var s = Children(body, end).FirstOrDefault(c => c.Type == "stbl");
                if (s.Type is not null) stbl = (s.Body, s.End);
            }
        }
        if (scale == 0 || stbl.End == 0) return;
        if (handler == "vide" && Video.Count == 0) ParseStbl(stbl.Body, stbl.End, scale, Video, video: true);
        else if (handler == "soun" && Audio.Count == 0) ParseStbl(stbl.Body, stbl.End, scale, Audio, video: false);
    }

    private void ParseStbl(long from, long to, uint scale, List<Mp4Sample> into, bool video)
    {
        List<uint> durations = [], sizes = [];
        List<long> chunks = [];
        List<(uint FirstChunk, uint PerChunk)> stsc = [];
        HashSet<uint>? sync = null;
        bool isAvc = !video;
        foreach (var (type, body, end) in Children(from, to))
        {
            var b = ReadAt(body, (int)(end - body));
            uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
            switch (type)
            {
                case "stsd" when video:
                    isAvc = ParseAvcEntry(b);
                    break;
                case "stts":
                    for (uint i = 0, n = U32(4); i < n; i++)
                        for (uint k = 0, count = U32(8 + (int)i * 8); k < count; k++) durations.Add(U32(12 + (int)i * 8));
                    break;
                case "stss":
                    sync = [];
                    for (uint i = 0, n = U32(4); i < n; i++) sync.Add(U32(8 + (int)i * 4));
                    break;
                case "stsz":
                    {
                        uint fixedSize = U32(4), n = U32(8);
                        for (uint i = 0; i < n; i++) sizes.Add(fixedSize != 0 ? fixedSize : U32(12 + (int)i * 4));
                        break;
                    }
                case "stsc":
                    for (uint i = 0, n = U32(4); i < n; i++) stsc.Add((U32(8 + (int)i * 12), U32(12 + (int)i * 12)));
                    break;
                case "stco":
                    for (uint i = 0, n = U32(4); i < n; i++) chunks.Add(U32(8 + (int)i * 4));
                    break;
                case "co64":
                    for (uint i = 0, n = U32(4); i < n; i++) chunks.Add(BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(8 + (int)i * 8)));
                    break;
            }
        }
        if (!isAvc) return;

        // Sample offsets: walk the chunks, each holding stsc's count of samples back to back.
        var offsets = new List<long>(sizes.Count);
        int sample = 0;
        for (int c = 0; c < chunks.Count && sample < sizes.Count; c++)
        {
            uint chunkNo = (uint)c + 1, per = 0;
            foreach (var (first, count) in stsc) if (first <= chunkNo) per = count; else break;
            long at = chunks[c];
            for (uint k = 0; k < per && sample < sizes.Count; k++, sample++) { offsets.Add(at); at += sizes[sample]; }
        }
        long ticks = 0;
        for (int i = 0; i < offsets.Count; i++)
        {
            uint d = i < durations.Count ? durations[i] : durations.Count > 0 ? durations[^1] : 0;
            into.Add(new Mp4Sample(offsets[i], (int)sizes[i], ticks * 1000.0 / scale, d * 1000.0 / scale,
                !video || sync is null || sync.Contains((uint)i + 1)));
            ticks += d;
        }
    }

    /// <summary>The avc1 sample entry: picture size, SPS and PPS. False if the video isn't H.264.</summary>
    private bool ParseAvcEntry(byte[] stsd)
    {
        // stsd: version/flags (4), entry count (4), then the entry box.
        if (stsd.Length < 16 || Encoding.ASCII.GetString(stsd, 12, 4) is not ("avc1" or "avc3")) return false;
        int entry = 8;
        Width = BinaryPrimitives.ReadUInt16BigEndian(stsd.AsSpan(entry + 32));
        Height = BinaryPrimitives.ReadUInt16BigEndian(stsd.AsSpan(entry + 34));
        int entryEnd = entry + (int)BinaryPrimitives.ReadUInt32BigEndian(stsd.AsSpan(entry));
        for (int at = entry + 86; at + 8 <= Math.Min(entryEnd, stsd.Length);)
        {
            int size = (int)BinaryPrimitives.ReadUInt32BigEndian(stsd.AsSpan(at));
            if (size < 8) break;
            if (Encoding.ASCII.GetString(stsd, at + 4, 4) == "avcC")
            {
                var c = stsd.AsSpan(at + 8, size - 8);
                int p = 5, nSps = c[p++] & 0x1F;
                for (int i = 0; i < nSps; i++)
                {
                    int len = BinaryPrimitives.ReadUInt16BigEndian(c[p..]); p += 2;
                    if (i == 0) Sps = c.Slice(p, len).ToArray();
                    p += len;
                }
                int nPps = c[p++];
                for (int i = 0; i < nPps; i++)
                {
                    int len = BinaryPrimitives.ReadUInt16BigEndian(c[p..]); p += 2;
                    if (i == 0) Pps = c.Slice(p, len).ToArray();
                    p += len;
                }
            }
            at += size;
        }
        return true;
    }
}

/// <summary>
/// Trimming a clip without re-encoding: the copy has to start on a keyframe, so the start moves back to the
/// keyframe at or before the chosen time; the end is exact (to the frame).
/// </summary>
public static class ClipTrim
{
    /// <summary>The frames to keep for <paramref name="startMs"/>..<paramref name="endMs"/> (first and last index, inclusive).</summary>
    public static (int First, int Last) Range(IReadOnlyList<Mp4Sample> video, double startMs, double endMs)
    {
        if (video.Count == 0) return (0, -1);
        int first = 0;
        for (int i = 0; i < video.Count && video[i].AtMs <= startMs; i++)
            if (video[i].Keyframe) first = i;
        int last = first;
        while (last + 1 < video.Count && video[last + 1].AtMs < endMs) last++;
        return (first, last);
    }

    /// <summary>Where a trim from <paramref name="startMs"/> really starts (the keyframe at or before it).</summary>
    public static double SnapStart(IReadOnlyList<Mp4Sample> video, double startMs) =>
        video.Count == 0 ? 0 : video[Range(video, startMs, startMs).First].AtMs;

    /// <summary>The keyframes' times (ms): the places a trimmed copy can start.</summary>
    public static List<double> Keyframes(IReadOnlyList<Mp4Sample> video) => video.Where(s => s.Keyframe).Select(s => s.AtMs).ToList();

    /// <summary>
    /// Writes <paramref name="startMs"/>..<paramref name="endMs"/> of the clip to <paramref name="path"/> with its sound.
    /// Returns the copy's length in seconds (0: nothing to save, and no file is left behind).
    /// </summary>
    public static double Save(Mp4Reader clip, string path, double startMs, double endMs)
    {
        var (first, last) = Range(clip.Video, startMs, endMs);
        if (last - first < 1) return 0;
        double t0 = clip.Video[first].AtMs, t1 = clip.Video[last].AtMs + clip.Video[last].DurationMs;
        var frames = new List<ClipFrame>(last - first + 1);
        for (int i = first; i <= last; i++) frames.Add(clip.VideoFrame(i) with { AtMs = clip.Video[i].AtMs - t0 });
        var audio = new List<ClipAudio>();
        for (int i = 0; i < clip.Audio.Count; i++)
            if (clip.Audio[i].AtMs >= t0 && clip.Audio[i].AtMs < t1) audio.Add(clip.AudioPacket(i) with { AtMs = clip.Audio[i].AtMs - t0 });
        try
        {
            using (var f = File.Create(path)) Mp4Writer.Write(f, frames, audio);
        }
        catch { try { File.Delete(path); } catch (IOException) { } throw; }
        return (t1 - t0) / 1000.0;
    }
}
