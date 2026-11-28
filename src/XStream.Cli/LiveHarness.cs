using System.Diagnostics;
using Concentus.Enums;
using Concentus.Structs;
using XStream.Core.Live;
using XStream.Core.Rtp;
using XStream.Core.Video;

/// <summary>
/// Go live without a console, to check the broadcast end to end against a local server:
///   xstream live-test &lt;rtmp(s)://host/app&gt; &lt;key&gt; [file.h264] [--seconds N] [--no-tone] [--insecure]
/// Streams the built-in test pattern (or an .h264 file) at 60 fps with a 440 Hz tone as Opus (like the console's
/// sound) through the real <see cref="LiveBroadcast"/>: the same FLV, AAC encoding, timestamps, keyframe requests
/// and reconnects a stream uses. --insecure accepts any TLS certificate (a local rtmps:// test server).
/// Never point it at a real Twitch or YouTube channel by accident: it really does go live.
/// </summary>
static class LiveHarness
{
    static string? Opt(string[] a, string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    static byte[] AnnexB(List<byte[]> nals)
    {
        var ms = new MemoryStream();
        foreach (var n in nals) { ms.Write([0, 0, 0, 1]); ms.Write(n); }
        return ms.ToArray();
    }

    public static int Run(string[] args)
    {
        var positional = args.Skip(1).Where((x, k) => !x.StartsWith("--") && args[k] != "--seconds").ToList();
        if (positional.Count < 2 || RtmpUrl.Parse(positional[0]) is not { } url)
        {
            Console.WriteLine("usage: xstream live-test <rtmp(s)://host/app> <key> [file.h264] [--seconds N] [--no-tone] [--insecure]");
            return 2;
        }
        string key = positional[1];
        var file = positional.Skip(2).FirstOrDefault();
        double seconds = double.TryParse(Opt(args, "--seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 20;
        var stream = file is not null ? File.ReadAllBytes(file) : TestPattern.Stream(80, 45, 600, 600); // 1280x720
        var aus = H264Packetizer.AccessUnits(stream).Select(au => (data: AnnexB(au), key: au.Any(n => (n[0] & 0x1F) == 5))).ToList();
        if (aus.Count == 0 || !aus.Any(a => a.key)) { Console.WriteLine("No keyframe in the video"); return 1; }

        bool wantKey = false;
        int keyAsks = 0;
        using var live = new LiveBroadcast(new LiveOptions
        {
            Url = url, StreamKey = key,
            KeyframeNeeded = () => { wantKey = true; keyAsks++; },
            Log = m => Console.WriteLine(m),
            Rtmp = new RtmpOptions { CertificateCheck = args.Contains("--insecure") ? (_, _, _, _) => true : null },
        });
        live.Changed += st => Console.WriteLine($"[{st.State}] {(st.Mbps > 0 ? $"{st.Mbps:F1} Mbps " : "")}{st.Problem}");

        OpusEncoder? opus = args.Contains("--no-tone") ? null : new OpusEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO) { Bitrate = 64000 };
        var pcm = new short[960 * 2]; var opusBuf = new byte[1500]; long sample = 0; ushort audioSeq = 0;
        var sw = Stopwatch.StartNew();
        double Now() => sw.Elapsed.TotalMilliseconds;
        double next = 0, nextAudio = 0;
        int i = 0; long frameNo = 0;
        var quit = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
        Console.WriteLine($"Streaming {(file is null ? "the test pattern" : Path.GetFileName(file))} to {url.TcUrl} for {seconds:F0} s. Ctrl+C to stop.");
        while (!quit.IsSet && Now() < seconds * 1000 && live.Status.State != LiveState.Failed)
        {
            if (Now() >= next)
            {
                // The console answers a keyframe request with an IDR: jump to the next one in the file.
                if (wantKey)
                {
                    wantKey = false;
                    int k = aus.FindIndex(i, x => x.key);
                    i = k >= 0 ? k : aus.FindIndex(x => x.key);
                }
                var (data, isKey) = aus[i];
                live.OnVideo(data, isKey, (uint)(frameNo * 1500));
                i = (i + 1) % aus.Count; frameNo++;
                next += 1000.0 / 60;
            }
            if (opus is not null && Now() >= nextAudio)
            {
                for (int n = 0; n < 960; n++, sample++) { short v = (short)(Math.Sin(sample * 2 * Math.PI * 440 / 48000) * 6000); pcm[2 * n] = pcm[2 * n + 1] = v; }
                int len = opus.Encode(pcm, 0, 960, opusBuf, 0, opusBuf.Length);
                if (len > 0) live.OnAudio(opusBuf.AsSpan(0, len).ToArray(), audioSeq++);
                nextAudio += 20;
            }
            Thread.Sleep(1);
        }
        var final = live.Status;
        Console.WriteLine($"Done: {final.State}, live for {final.Elapsed.TotalSeconds:F1} s, {keyAsks} keyframe requests{(final.Problem is { } p ? ", " + p : "")}");
        return final.State == LiveState.Failed ? 1 : 0;
    }
}
