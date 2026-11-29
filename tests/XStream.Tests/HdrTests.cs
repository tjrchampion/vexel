using System.Diagnostics;
using XStream.Core.Pc;
using XStream.Core.Rtp;
using XStream.Core.Video;

/// <summary>HDR: HEVC Main10 (PQ, BT.2020) decoded to 10-bit pictures, from a real clip made with the ffmpeg command.</summary>
static class HdrTests
{
    private static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    /// <summary>
    /// A 640x360 HDR10 HEVC clip (30 frames, a keyframe every 10, no B-frames, parameter sets before each keyframe),
    /// as Annex-B access units, split at the access unit delimiters. Null (with why) without ffmpeg and libx265.
    /// </summary>
    internal static List<AccessUnit>? Clip(out string why)
    {
        why = "";
        string file = Path.Combine(Path.GetTempPath(), "vexel-hdr10-test.hevc");
        if (!File.Exists(file))
        {
            try
            {
                var psi = new ProcessStartInfo("ffmpeg", ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30",
                    "-frames:v", "30", "-pix_fmt", "yuv420p10le", "-c:v", "libx265",
                    "-x265-params", "aud=1:hdr10=1:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:keyint=10:min-keyint=10:bframes=0:repeat-headers=1:log-level=error",
                    "-f", "hevc", file]) { RedirectStandardError = true, RedirectStandardOutput = true };
                using var p = Process.Start(psi)!;
                p.WaitForExit(60_000);
                if (p.ExitCode != 0 || !File.Exists(file)) { why = "ffmpeg couldn't make the clip: " + p.StandardError.ReadToEnd().Trim(); return null; }
            }
            catch (Exception e) { why = "no ffmpeg command (" + e.GetType().Name + ")"; return null; }
        }
        var data = File.ReadAllBytes(file);
        // Access unit delimiter: start code, then NAL type 35 (header byte 0x46).
        var starts = new List<int>();
        for (int i = 0; i + 4 < data.Length; i++)
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] >> 1 & 0x3F) == 35) starts.Add(i > 0 && data[i - 1] == 0 ? i - 1 : i);
        var units = new List<AccessUnit>();
        for (int k = 0; k < starts.Count; k++)
        {
            int end = k + 1 < starts.Count ? starts[k + 1] : data.Length;
            var au = data[starts[k]..end];
            bool key = false; // an IRAP picture (NAL types 16-23) in it
            for (int i = 0; i + 3 < au.Length; i++)
                if (au[i] == 0 && au[i + 1] == 0 && au[i + 2] == 1 && (au[i + 3] >> 1 & 0x3F) is >= 16 and <= 23) { key = true; break; }
            units.Add(new AccessUnit(au, (uint)(k * 3000), key, k * 33.3));
        }
        return units;
    }

    public static readonly (string, Action)[] All =
    [
        ("HDR: Vexel's VideoToolbox decoder decodes HEVC Main10 to 10-bit pictures, none held back (macOS)", () =>
        {
            if (!OperatingSystem.IsMacOS()) { Console.WriteLine("        skipped: macOS only"); return; }
            if (Clip(out var why) is not { } clip) { Console.WriteLine("        skipped: " + why); return; }
            using var vt = new VideoToolboxDecoder(VideoCodec.Hevc);
            int pictures = 0, w = 0, h = 0; bool allTenBit = true; var lumas = new HashSet<int>();
            unsafe
            {
                foreach (var au in clip)
                {
                    using var pic = vt.Decode(au);
                    if (pic is null) continue;
                    pictures++; w = pic.Width; h = pic.Height;
                    allTenBit &= pic.Layout == PlaneLayout.P010;
                    lumas.Add(((ushort*)(pic.Plane(0) + pic.Pitch(0) * 180))[320] >> 6);
                }
            }
            Console.WriteLine($"        {vt.Backend}: {pictures} pictures {w}x{h}, held back {vt.HeldBack}, errors {vt.Errors}, {lumas.Count} distinct centre lumas");
            Eq(clip.Count, pictures, "pictures");
            Eq(0L, vt.HeldBack, "held back");
            True(w == 640 && h == 360, "picture size");
            True(allTenBit, "every picture P010 (10-bit)");
            True(lumas.Count > 3, "the moving test pattern changes the picture");
            True(lumas.All(l => l is >= 64 and <= 940), "luma inside the 10-bit video range (64-940)");
        }),
        ("HDR: FFmpeg decodes HEVC Main10 in software to top-aligned 16-bit planes (needs FFmpeg with HEVC)", () =>
        {
            if (Clip(out var why) is not { } clip) { Console.WriteLine("        skipped: " + why); return; }
            H264Decoder dec;
            try { dec = new H264Decoder(preferHardware: false, codecKind: VideoCodec.Hevc); }
            catch (Exception e) { Console.WriteLine("        skipped: " + e.Message); return; }
            using (dec)
            {
                int pictures = 0; bool aligned = true; PlaneLayout layout = PlaneLayout.Unsupported;
                unsafe
                {
                    foreach (var au in clip)
                    {
                        using var pic = dec.Decode(au);
                        if (pic is null) continue;
                        pictures++; layout = pic.Layout;
                        ushort* row = (ushort*)(pic.Plane(0) + pic.Pitch(0) * 100);
                        for (int x = 0; x < 640; x += 37) aligned &= (row[x] & 0x3F) == 0; // the low 6 bits are empty
                    }
                }
                Console.WriteLine($"        {H264Decoder.LibVersion}, {dec.Backend}: {pictures} pictures, {layout}");
                Eq(clip.Count, pictures, "pictures");
                Eq(PlaneLayout.Yuv420p16, layout, "layout");
                True(aligned, "10-bit samples moved to the top of each 16-bit sample");
            }
        }),
            ("HDR: a gaming PC is asked for HDR, sends HEVC Main10 and \"HDR on\", and it decodes to 10-bit (fake host)", () =>
        {
            if (Clip(out var why) is not { } clip) { Console.WriteLine("        skipped: " + why); return; }
            var hevc = clip.Select(a => (a.Data.ToArray(), a.IsKeyframe)).ToList();
            using var host = new PcFakeHost(new PcFakeHostOptions { HevcFrames = hevc, DropShardInSecondFrame = -1 });
            var root = Path.Combine(Path.GetTempPath(), "vexel-hdr-" + Guid.NewGuid().ToString("N"));
            var id = PcIdentity.LoadOrCreate(root);
            using var api = new GameStreamClient(id, "127.0.0.1", host.HttpPort, host.HttpsPort);
            var pair = Task.Run(() => api.PairAsync("4321", "Vexel HDR test", wait: TimeSpan.FromSeconds(10)));
            Thread.Sleep(200);
            host.EnterPin("4321");
            pair.GetAwaiter().GetResult();
            True((api.ServerInfoAsync().GetAwaiter().GetResult().CodecModeSupport & 0x200) != 0, "host offers HEVC Main10");

            using var stream = new PcStreamClient();
            var frames = new List<PcFrame>();
            VideoCodec? chosen = null;
            var hdrOn = new TaskCompletionSource<bool>();
            stream.Frame += (f, _) => { lock (frames) frames.Add(f); };
            stream.CodecChosen += c => chosen = c;
            stream.HdrModeChanged += on => hdrOn.TrySetResult(on);
            var app = api.AppListAsync().GetAwaiter().GetResult()[0];
            stream.StartAsync(api, app.Id, new PcLaunchOptions { Width = 640, Height = 360, Fps = 30, BitrateKbps = 10_000, Hdr = true }, packetSize: 1024)
                .GetAwaiter().GetResult();
            Eq("1", host.LastHdrMode, "launch asked for hdrMode");
            Eq(VideoCodec.Hevc, chosen, "codec agreed before the first frame");
            True(stream.Hdr, "stream is HDR");
            var t0 = DateTime.UtcNow;
            while (frames.Count < 15 && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
            True(hdrOn.Task.Wait(TimeSpan.FromSeconds(5)) && hdrOn.Task.Result, "the PC said HDR on");
            True(frames.Count >= 15, $"frames: {frames.Count}");

            // What came through is the PC's HEVC, and it decodes to 10-bit pictures.
            using var dec = VideoDecoder.Create(true, default, VideoCodec.Hevc);
            int pictures = 0; bool tenBit = true;
            PcFrame[] got; lock (frames) got = [.. frames.Take(15)];
            foreach (var f in got)
            {
                using var pic = dec.Decode(new AccessUnit(f.Data, f.RtpTimestamp, f.Keyframe, 0));
                if (pic is null) continue;
                pictures++; tenBit &= pic.Layout is PlaneLayout.P010 or PlaneLayout.Yuv420p16 or PlaneLayout.D3D11;
            }
            Console.WriteLine($"        {dec.Backend}: {pictures} of {got.Length} frames decoded, HDR on from the PC");
            True(pictures >= 14, $"pictures: {pictures}");
            True(tenBit, "10-bit pictures");
            stream.Stop();
        }),
        ("HDR: asking a PC without HEVC Main10 for HDR falls back to H.264, and the stream settings say so", () =>
        {
            var sdr = PcRtspClient.Announce("10.0.0.2", new PcLaunchOptions(), 1392, 0);
            var hdr = PcRtspClient.Announce("10.0.0.2", new PcLaunchOptions { Hdr = true }, 1392, 0);
            Eq("0", PcRtspClient.AnnounceValue(sdr, "x-nv-vqos[0].bitStreamFormat"));
            Eq("1", PcRtspClient.AnnounceValue(hdr, "x-nv-vqos[0].bitStreamFormat"));
            Eq("1", PcRtspClient.AnnounceValue(hdr, "x-nv-video[0].dynamicRangeMode"));
            Eq("4", PcRtspClient.AnnounceValue(hdr, "x-nv-video[0].encoderCscMode")); // BT.2020, limited range

            using var host = new PcFakeHost(new PcFakeHostOptions { Frames = 10 }); // H.264 only
            var id = PcIdentity.LoadOrCreate(Path.Combine(Path.GetTempPath(), "vexel-hdr-" + Guid.NewGuid().ToString("N")));
            using var api = new GameStreamClient(id, "127.0.0.1", host.HttpPort, host.HttpsPort);
            var pair = Task.Run(() => api.PairAsync("4321", "Vexel HDR test", wait: TimeSpan.FromSeconds(10)));
            Thread.Sleep(200);
            host.EnterPin("4321");
            pair.GetAwaiter().GetResult();
            using var stream = new PcStreamClient();
            VideoCodec? chosen = null;
            stream.CodecChosen += c => chosen = c;
            stream.StartAsync(api, api.AppListAsync().GetAwaiter().GetResult()[0].Id, new PcLaunchOptions { Hdr = true }, packetSize: 1024).GetAwaiter().GetResult();
            Eq(VideoCodec.H264, chosen, "H.264");
            True(!stream.Hdr, "not HDR");
            Eq(null, host.LastHdrMode, "no hdrMode in the launch");
            stream.Stop();
        }),
    ];
}
