using XStream.Core.Captures;
using XStream.Core.Video;

/// <summary>The Clips page's model: capture notes (sidecars), filing by game, renaming, and trimming clips on keyframes.</summary>
static class CaptureTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static string TempFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vexel-captures-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Touch(string dir, string name, DateTime at)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTime(path, at);
        return path;
    }

    /// <summary>A synthetic H.264 stream split into frames: 30 fps, a keyframe every <paramref name="gop"/> frames.</summary>
    private static List<ClipFrame> Frames(int count, int gop) => Split(TestPattern.Stream(4, 3, count, gop));

    /// <summary>An Annex B stream to frames (a new frame at each SPS or second slice), 30 fps.</summary>
    private static List<ClipFrame> Split(byte[] annexB)
    {
        var frames = new List<ClipFrame>();
        var cur = new MemoryStream();
        bool slice = false, key = false;
        void Flush()
        {
            if (cur.Length > 0) frames.Add(new ClipFrame(cur.ToArray(), frames.Count * (1000.0 / 30), key));
            cur = new MemoryStream(); slice = false; key = false;
        }
        foreach (var nal in Mp4Writer.Nals(annexB))
        {
            int type = nal.Span[0] & 0x1F;
            if (type == 7 || (type is 1 or 5 && slice)) Flush();
            if (type == 5) key = true;
            if (type is 1 or 5) slice = true;
            cur.Write([0, 0, 0, 1]); cur.Write(nal.Span);
        }
        Flush();
        return frames;
    }

    private static Mp4Reader WriteAndOpen(List<ClipFrame> frames, List<ClipAudio> audio)
    {
        var ms = new MemoryStream();
        Mp4Writer.Write(ms, frames, audio);
        ms.Position = 0;
        return Mp4Reader.Open(ms);
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Capture note: written beside the capture in .vexel and read back", () =>
        {
            var dir = TempFolder();
            try
            {
                var clip = Touch(dir, "Vexel Achievement - First Steps 2026-11-28 20.15.03.mp4", DateTime.Now);
                Eq(null, CaptureFiles.Read(clip), "no note yet");
                var info = new CaptureInfo
                {
                    Kind = CaptureKind.Achievement, Game = "Skyline Rally", TitleId = "1234", Console = "Living Room",
                    Achievement = "First Steps", Gamerscore = 20, Seconds = 25.5, At = new DateTime(2026, 11, 28, 20, 15, 3),
                };
                CaptureFiles.Write(clip, info);
                True(File.Exists(Path.Combine(dir, ".vexel", Path.GetFileName(clip) + ".json")), "sidecar in .vexel");
                Eq(info, CaptureFiles.Read(clip), "round trip");
                True(File.ReadAllText(CaptureFiles.SidecarPath(clip)).Contains("\"Achievement\""), "kind saved by name");
                File.WriteAllText(CaptureFiles.SidecarPath(clip), "{ not json");
                Eq(null, CaptureFiles.Read(clip), "a damaged note is ignored");
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Capture names: Vexel's own file names say the kind, console and time", () =>
        {
            var shot = CaptureLibrary.FromName("/x/Vexel Living Room 2026-11-28 20.15.03.png");
            Eq(CaptureKind.Screenshot, shot.Kind); Eq("Living Room", shot.Console);
            Eq(new DateTime(2026, 11, 28, 20, 15, 3), shot.At!.Value);
            var ach = CaptureLibrary.FromName("/x/Vexel Achievement - Big Win 2026-11-28 21.00.00.mp4");
            Eq(CaptureKind.Achievement, ach.Kind); Eq("Big Win", ach.Achievement); Eq(null, ach.Console);
            var clip = CaptureLibrary.FromName("/x/Vexel 2026-11-28 21.00.00 trimmed.mp4");
            Eq(CaptureKind.Clip, clip.Kind); Eq(null, clip.Console);
            var renamed = CaptureLibrary.FromName("/x/my best goal.mp4");
            Eq(CaptureKind.Clip, renamed.Kind); Eq(null, renamed.At);
        }),
        ("Clips page: newest game first, newest capture first, unknown games last, filters", () =>
        {
            var dir = TempFolder();
            try
            {
                var t = new DateTime(2026, 11, 20, 12, 0, 0);
                var a1 = Touch(dir, "a1.png", t);
                var a2 = Touch(dir, "a2.mp4", t.AddHours(3));
                var b1 = Touch(dir, "b1.mp4", t.AddHours(2));
                var other = Touch(dir, "Vexel Xbox 2026-11-28 09.00.00.png", t);  // newest of all, but no game
                Touch(dir, "notes.txt", t);
                CaptureFiles.Write(a1, new CaptureInfo { Kind = CaptureKind.Screenshot, Game = "Alpha", At = t });
                CaptureFiles.Write(a2, new CaptureInfo { Kind = CaptureKind.Clip, Game = "Alpha", At = t.AddHours(3), Seconds = 30 });
                CaptureFiles.Write(b1, new CaptureInfo { Kind = CaptureKind.Achievement, Game = "Beta", At = t.AddHours(2), Achievement = "Win" });

                var all = CaptureLibrary.Scan([dir, dir]);
                Eq(4, all.Count, "text files and duplicate folders ignored");
                Eq(other, all[0].Path, "newest first overall");
                var groups = CaptureLibrary.Group(all);
                Eq("Alpha,Beta,Other", string.Join(",", groups.Select(g => g.Game)));
                Eq(a2, groups[0].Items[0].Path, "newest first in a game");
                Eq("Alpha,Beta,Other", string.Join(",", CaptureLibrary.Games(all)));

                Eq(2, all.Count(c => CaptureLibrary.Matches(c, CaptureFilter.Screenshots)), "screenshots");
                Eq(2, all.Count(c => CaptureLibrary.Matches(c, CaptureFilter.Clips)), "clips include achievement clips");
                Eq(b1, all.Single(c => CaptureLibrary.Matches(c, CaptureFilter.Achievements)).Path, "achievements");
                var alphaClips = CaptureLibrary.Group(all, CaptureFilter.Clips, "Alpha");
                Eq(1, alphaClips.Count); Eq(a2, alphaClips[0].Items.Single().Path);
                Eq(0, CaptureLibrary.Group(all, CaptureFilter.Achievements, "Alpha").Count, "nothing matches: no groups");
                Eq("Other", all[0].GameLabel);
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Rename and delete take the note and thumbnail along", () =>
        {
            var dir = TempFolder();
            try
            {
                var clip = Touch(dir, "Vexel Xbox 2026-11-28 20.00.00.mp4", DateTime.Now);
                CaptureFiles.Write(clip, new CaptureInfo { Kind = CaptureKind.Clip, Game = "Alpha" });
                File.WriteAllBytes(CaptureFiles.ThumbnailPath(clip), [9]);
                var renamed = CaptureLibrary.Rename(clip, "  Best: goal?  ");
                Eq(Path.Combine(dir, "Best goal.mp4"), renamed, "unsafe characters dropped, extension kept");
                True(!File.Exists(clip) && File.Exists(renamed), "file moved");
                Eq("Alpha", CaptureFiles.Read(renamed)?.Game, "note moved");
                True(File.Exists(CaptureFiles.ThumbnailPath(renamed)), "thumbnail moved");
                Touch(dir, "Taken.mp4", DateTime.Now);
                try { CaptureLibrary.Rename(renamed, "Taken"); throw new Exception("renamed over another file"); } catch (IOException) { }
                Eq(null, CaptureLibrary.CleanName(" /:? "), "nothing usable");

                Eq(Path.Combine(dir, "Best goal trimmed.mp4"), CaptureLibrary.TrimmedPath(renamed));
                Touch(dir, "Best goal trimmed.mp4", DateTime.Now);
                Eq(Path.Combine(dir, "Best goal trimmed 2.mp4"), CaptureLibrary.TrimmedPath(Path.Combine(dir, "Best goal trimmed.mp4")), "trimming a trim");

                CaptureLibrary.Delete(renamed);
                True(!File.Exists(renamed) && !File.Exists(CaptureFiles.SidecarPath(renamed)) && !File.Exists(CaptureFiles.ThumbnailPath(renamed)), "all gone");
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("MP4 reader reads back what the clip writer wrote", () =>
        {
            var frames = Frames(90, 30);
            var audio = Enumerable.Range(0, 150).Select(i => new ClipAudio([0xFC, (byte)i, 1, 2], i * 20.0)).ToList(); // 20 ms Opus packets
            using var r = WriteAndOpen(frames, audio);
            Eq(90, r.Video.Count, "frames"); Eq(150, r.Audio.Count, "audio packets");
            Eq(64, r.Width); Eq(48, r.Height);
            Eq("0,30,60", string.Join(",", r.Video.Select((s, i) => (s, i)).Where(x => x.s.Keyframe).Select(x => x.i)), "keyframes");
            True(Math.Abs(r.Video[45].AtMs - 1500) < 0.1, $"frame times ({r.Video[45].AtMs})");
            True(Math.Abs(r.DurationMs - 3000) < 0.5, $"duration ({r.DurationMs})");
            // Frames come back as Annex B with the parameter sets in front of keyframes, like the console's.
            Eq(Convert.ToHexString(frames[0].AnnexB), Convert.ToHexString(r.ReadVideo(0)), "keyframe bytes");
            Eq(Convert.ToHexString(frames[7].AnnexB), Convert.ToHexString(r.ReadVideo(7)), "P frame bytes");
            Eq(Convert.ToHexString(audio[42].Opus), Convert.ToHexString(r.ReadAudio(42)), "audio bytes");
            True(Math.Abs(r.Audio[42].AtMs - 840) < 0.1, "audio times");
            Eq(30, H264Format.Parse(r.Sps)!.Level, "SPS");
        }),
        ("Trim: starts on the keyframe at or before the start, ends at the chosen end", () =>
        {
            var frames = Frames(300, 60); // 10 s, keyframes every 2 s
            using var r = WriteAndOpen(frames, []);
            Eq((60, 149), ClipTrim.Range(r.Video, 3000, 5000), "3-5 s keeps 2 s (keyframe) to the frame before 5 s");
            Eq((120, 120 + 59), ClipTrim.Range(r.Video, 4000, 6000), "a start on a keyframe stays put");
            Eq((0, 299), ClipTrim.Range(r.Video, -100, 99_999), "whole clip");
            Eq(2000.0, ClipTrim.SnapStart(r.Video, 3999), "snaps back");
            Eq(4000.0, ClipTrim.SnapStart(r.Video, 4000), "exact keyframe");
            Eq("0,2000,4000,6000,8000", string.Join(",", ClipTrim.Keyframes(r.Video).Select(k => Math.Round(k))), "keyframe times");
        }),
        ("Trim: the copy is a playable clip of just that part, with its sound", () =>
        {
            var dir = TempFolder();
            try
            {
                var frames = Frames(300, 60);
                var audio = Enumerable.Range(0, 500).Select(i => new ClipAudio([0xFC, (byte)(i & 0xFF), (byte)(i >> 8)], i * 20.0)).ToList();
                var src = Path.Combine(dir, "clip.mp4");
                using (var f = File.Create(src)) Mp4Writer.Write(f, frames, audio);
                using var r = Mp4Reader.Open(src);
                var dst = CaptureLibrary.TrimmedPath(src);
                double secs = ClipTrim.Save(r, dst, 4500, 7000);
                True(Math.Abs(secs - 3.0) < 0.05, $"4-7 s ({secs})");
                using var t = Mp4Reader.Open(dst);
                Eq(90, t.Video.Count, "frames kept");
                True(t.Video[0].Keyframe && t.Video[0].AtMs == 0, "starts on a keyframe at 0");
                Eq(Convert.ToHexString(frames[120].AnnexB), Convert.ToHexString(t.ReadVideo(0)), "first frame is the 4 s keyframe");
                Eq(150, t.Audio.Count, "3 s of 20 ms packets");
                Eq(Convert.ToHexString(audio[200].Opus), Convert.ToHexString(t.ReadAudio(0)), "sound from 4 s");
                Eq(0.0, ClipTrim.Save(r, Path.Combine(dir, "none.mp4"), 9000, 8000), "end before the start: nothing to save");
                True(!File.Exists(Path.Combine(dir, "none.mp4")), "no empty file left");
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Clip preview: decodes a saved clip's frames to RGB (needs a decoder)", () =>
        {
            var dir = TempFolder();
            try
            {
                // 320x240: left half red, right half blue for the first keyframe, then all green for the second.
                byte[] Picture(int k)
                {
                    var px = new byte[320 * 240 * 4];
                    for (int i = 0; i < 320 * 240; i++)
                    {
                        bool left = i % 320 < 160;
                        (px[i * 4], px[i * 4 + 1], px[i * 4 + 2]) = k == 0 ? (left ? ((byte)220, (byte)30, (byte)30) : ((byte)30, (byte)30, (byte)220)) : ((byte)30, (byte)200, (byte)30);
                        px[i * 4 + 3] = 255;
                    }
                    return px;
                }
                var stream = TestPattern.Pictures(20, 15, 20, 10, Picture);
                var frames = Split(stream);
                var path = Path.Combine(dir, "p.mp4");
                using (var f = File.Create(path)) Mp4Writer.Write(f, frames, []);
                ClipPreview preview;
                try { preview = ClipPreview.Open(path); }
                catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException or InvalidOperationException)
                { Console.WriteLine("        skipped: no decoder (" + e.Message + ")"); return; }
                using (preview)
                {
                    using (var first = preview.Frame(0))
                        True(first is not null, $"decoded the first frame ({preview.Clip.Video.Count} frames, {preview.Clip.Width}x{preview.Clip.Height}, layout {first?.Layout})");
                    var thumb = preview.Thumbnail()!.Value;
                    Eq(320, thumb.Width); Eq(240, thumb.Height);
                    int L(int x, int c) => thumb.Rgba[(120 * 320 + x) * 4 + c];
                    True(L(40, 0) > 180 && L(40, 2) < 70, $"left is red ({L(40, 0)},{L(40, 1)},{L(40, 2)})");
                    True(L(280, 2) > 180 && L(280, 0) < 70, $"right is blue ({L(280, 0)},{L(280, 1)},{L(280, 2)})");
                    Eq(15, preview.IndexAt(500));
                    using var later = preview.Frame(15); // from the second keyframe
                    var px = PictureToRgb.Rgba(later!, preview.Format)!;
                    True(px[1] > 160 && px[0] < 70, $"second keyframe is green ({px[0]},{px[1]},{px[2]})");
                }
            }
            finally { Directory.Delete(dir, true); }
        }),
        ("Sample clip pictures: full-picture keyframes are valid H.264 the reader can index", () =>
        {
            int keys = 0;
            var stream = TestPattern.Pictures(2, 2, 10, 5, k => { keys++; return Enumerable.Repeat((byte)(k * 100), 32 * 32 * 4).ToArray(); });
            Eq(2, keys, "one picture per keyframe");
            var f = H264Format.FromAccessUnit(stream);
            Eq(32, f!.Width);
            True(stream.Length > 2 * 32 * 32 * 3 / 2, "every pixel stored");
        }),
    ];
}
