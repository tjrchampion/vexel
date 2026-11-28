using System.Diagnostics;
using XStream.Core.Audio;
using XStream.Core.Together;
using XStream.Player;

/// <summary>
/// Play together voice chat: the wire format, the jitter buffer (order, loss, lateness, lag), mixing levels, the
/// host passing voice between guests, voice going ahead of video, and host and guest talking over loopback with loss.
/// All synthetic sound: no microphone or speakers are opened.
/// </summary>
static class VoiceTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }
    private static void Near(double expected, double actual, double tol)
    {
        if (Math.Abs(expected - actual) > tol) throw new Exception($"expected {expected} ± {tol}, got {actual}");
    }

    /// <summary>
    /// <paramref name="count"/> frames of synthetic speech: blocks of five loud tone frames and five silent ones, so the
    /// order they come out in can be checked from their levels.
    /// </summary>
    private static List<byte[]> Speech(int count, double amplitude = 0.3, double hz = 440)
    {
        var enc = new VoiceEncoder();
        var pcm = new short[VoiceEncoder.FrameSamples];
        long sample = 0;
        var frames = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            if (Loud(i)) VoiceEncoder.Tone(pcm, ref sample, hz, amplitude);
            else { Array.Clear(pcm); sample += pcm.Length; }
            frames.Add(enc.Encode(pcm));
        }
        return frames;
    }
    private static bool Loud(int i) => i % 10 < 5;
    /// <summary>The middle of a block (away from the edges, where Opus's overlap blurs loud into quiet).</summary>
    private static bool Settled(int i) => i % 5 is 2 or 3;

    /// <summary>Pull 20 ms at a time on a pretend playback clock until the buffer has nothing more; the peak of each frame played.</summary>
    private static List<float> Drain(VoiceJitterBuffer b, ref double now, int maxFrames = 2000)
    {
        var pcm = new short[VoiceJitterBuffer.FrameSamples];
        var levels = new List<float>();
        int idle = 0;
        for (int k = 0; k < maxFrames && idle < 10; k++, now += 20)
        {
            if (b.Pull(pcm, now)) { levels.Add(VoiceEncoder.Peak(pcm)); idle = 0; }
            else idle++;
        }
        return levels;
    }

    private static TogetherHost StartHost(out TogetherInvite invite, double maxKbps = 15_000, double lossPct = 0)
    {
        var host = new TogetherHost(new TogetherHostOptions
        {
            HostName = "Alex", Stun = false, PortMapping = false, Loopback = true, MaxKbps = maxKbps, MinKbps = Math.Min(5_000, maxKbps), SimulatedLossPct = lossPct,
            GatherTimeout = TimeSpan.FromMilliseconds(50),
        }, slot => slot == 0);
        var ready = new ManualResetEventSlim();
        host.InviteReady += _ => ready.Set();
        host.Start();
        True(ready.Wait(5000), "invite ready");
        invite = TogetherInvite.TryParse(host.Invite, out var why)!;
        True(invite is not null, why);
        return host;
    }

    private static TogetherClient Join(TogetherInvite invite, string name, double lossPct = 0)
    {
        var c = new TogetherClient(invite, new TogetherClientOptions { Name = name, Stun = false, SimulatedLossPct = lossPct });
        var joined = new ManualResetEventSlim();
        c.Joined += _ => joined.Set();
        c.Start();
        True(joined.Wait(5000), name + " joined");
        return c;
    }

    private static bool WaitFor(Func<bool> done, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < ms) Thread.Sleep(10);
        return done();
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("Voice: voice and roster messages round-trip, and bad ones are refused", () =>
        {
            var opus = Enumerable.Range(0, 90).Select(i => (byte)i).ToArray();
            var b = new byte[TogetherMessages.MaxBody];
            int n = TogetherMessages.Voice(b, 2, 65_535, opus);
            Eq(TogetherMsg.Voice, TogetherMessages.TypeOf(b));
            True(TogetherMessages.ReadVoice(b.AsSpan(0, n), out byte speaker, out ushort seq, out var back), "voice reads");
            Eq((byte)2, speaker); Eq((ushort)65_535, seq);
            True(back.SequenceEqual(opus), "Opus intact");
            True(!TogetherMessages.ReadVoice(b.AsSpan(0, TogetherMessages.VoiceHeaderSize), out _, out _, out _), "no Opus: refused");
            var huge = new byte[TogetherMessages.VoiceHeaderSize + TogetherMessages.MaxVoicePayload + 1];
            huge[0] = (byte)TogetherMsg.Voice;
            True(!TogetherMessages.ReadVoice(huge, out _, out _, out _), "too long: refused");
            bool threw = false;
            try { TogetherMessages.Voice(new byte[2000], 0, 0, new byte[TogetherMessages.MaxVoicePayload + 1]); } catch (ArgumentException) { threw = true; }
            True(threw, "the writer won't make one too long");

            RosterEntry[] people = [new(0, "Alex"), new(1, "Sam"), new(3, "Jordan with a very long name that gets cut short")];
            n = TogetherMessages.Roster(b, people);
            True(TogetherMessages.ReadRoster(b.AsSpan(0, n), out var got), "roster reads");
            Eq(3, got.Length);
            Eq(new RosterEntry(1, "Sam"), got[1]);
            True(got[2].Name.Length <= 32 && got[2].Name.StartsWith("Jordan"), "long names cut");
            b[2] = 7; // a slot that can't exist
            True(!TogetherMessages.ReadRoster(b.AsSpan(0, n), out _), "bad slot: refused");
            True(!TogetherMessages.ReadRoster(b.AsSpan(0, 5), out _), "cut short: refused");
        }),
        ("Voice: the launcher's mute and volume commands parse and round-trip", () =>
        {
            Eq(new TogetherCommand(TogetherCommandKind.Mute, 2, Value: 1), TogetherCommand.TryParse("together mute 2 on"));
            Eq(new TogetherCommand(TogetherCommandKind.Mute, 1, Value: 0), TogetherCommand.TryParse("together mute 1 off"));
            Eq(new TogetherCommand(TogetherCommandKind.Volume, 3, Value: 150), TogetherCommand.TryParse("together volume 3 150"));
            foreach (var bad in (string[])["together mute", "together mute 1", "together mute 0 on", "together mute 4 on", "together mute 1 yes",
                         "together volume 1", "together volume 1 201", "together volume 1 -5", "together volume x 50", "together mute 1 on extra"])
                Eq(null, TogetherCommand.TryParse(bad));
            foreach (var c in (TogetherCommand[])[new(TogetherCommandKind.Mute, 1, Value: 1), new(TogetherCommandKind.Mute, 3), new(TogetherCommandKind.Volume, 2, Value: 75)])
                Eq(c, TogetherCommand.TryParse(c.ToLine()));
            Eq(125, TogetherVoice.StepVolume(100, 1));
            Eq(75, TogetherVoice.StepVolume(100, -1));
            Eq(200, TogetherVoice.StepVolume(200, 1));
            Eq(25, TogetherVoice.StepVolume(200, 0)); // a press goes round
            Eq(25, TogetherVoice.StepVolume(0, -1));
        }),
        ("Voice: status carries who's talking, mutes and volumes, and older lines still read", () =>
        {
            var st = new TogetherStatus
            {
                Role = "host", Players = 2, Voice = true, YouTalking = true,
                People = [new TogetherPlayer { Slot = 1, Name = "Sam", Talking = true, VoiceMuted = true, VoiceVolume = 150 }],
            };
            var t = PlayerEvent.TryParse(new PlayerEvent { Type = "together", Together = st }.ToLine())!.Together!;
            True(t.Voice && t.YouTalking, "voice and you talking");
            Eq(st.People[0] with { PingMs = t.People![0].PingMs }, t.People[0]);
            var old = PlayerEvent.TryParse(PlayerEvent.Prefix + "{\"Type\":\"together\",\"Together\":{\"Role\":\"host\",\"Players\":2,\"People\":[{\"Slot\":1,\"Name\":\"Sam\"}]}}")!.Together!;
            True(!old.Voice && !old.People![0].Talking && !old.People[0].VoiceMuted, "older lines: no voice");
            Eq(100, old.People[0].VoiceVolume);
        }),
        ("Voice: the jitter buffer plays packets in order whatever order they arrive in", () =>
        {
            var frames = Speech(100);
            using var b = new VoiceJitterBuffer();
            // Arrive in shuffled pairs and triples (a packet up to two places early or late), starting near the wrap.
            var order = Enumerable.Range(0, frames.Count).ToList();
            var rng = new Random(3);
            for (int i = 0; i + 2 < order.Count; i += 3)
                if (rng.Next(2) == 0) (order[i], order[i + 2]) = (order[i + 2], order[i]); else (order[i], order[i + 1]) = (order[i + 1], order[i]);
            double now = 0;
            var levels = new List<float>();
            var pcm = new short[VoiceJitterBuffer.FrameSamples];
            ushort first = 65_500; // through 65535 -> 0
            for (int k = 0; k < order.Count; k++)
            {
                b.Push((ushort)(first + order[k]), frames[order[k]], now);
                if (b.Pull(pcm, now)) levels.Add(VoiceEncoder.Peak(pcm));
                now += 20;
            }
            levels.AddRange(Drain(b, ref now));
            Eq(100L, b.Decoded);
            Eq(0L, b.Late); Eq(0L, b.Recovered);
            Eq((long)b.MaxConcealed, b.Concealed); // only the short fade after the last one
            for (int i = 0; i < 100; i++)
                if (Settled(i)) True(Loud(i) ? levels[i] > 0.1 : levels[i] < 0.02, $"frame {i} came out in its place (level {levels[i]:F3})");
        }),
        ("Voice: lost packets are rebuilt from FEC or concealed, late and repeated ones dropped", () =>
        {
            var frames = Speech(200);
            using var b = new VoiceJitterBuffer();
            double now = 0;
            var pcm = new short[VoiceJitterBuffer.FrameSamples];
            int played = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                bool lost = i % 10 == 3 || i is 100 or 101 or 102; // one in ten, and a burst of three
                if (!lost) b.Push((ushort)i, frames[i], now);
                if (i == 50) b.Push(50, frames[50], now); // a repeat
                if (b.Pull(pcm, now)) played++;
                now += 20;
            }
            double end = now;
            played += Drain(b, ref end).Count;
            Eq(200 + b.MaxConcealed, played); // every 20 ms filled (nothing skipped, no gaps), and a short fade once they stop
            True(b.Recovered >= 15, $"single losses rebuilt from the next packet's FEC ({b.Recovered})");
            True(b.Concealed >= 1, $"the burst's first packets concealed ({b.Concealed})");
            Eq(1L, b.Duplicates);
            // Now a packet that turns up after its turn: dropped, not played late.
            b.Push(5, frames[5], end);
            Eq(1L, b.Late);
        }),
        ("Voice: the buffer starts after 60 ms, goes quiet when talking stops, and never lets lag build", () =>
        {
            var frames = Speech(60);
            using var b = new VoiceJitterBuffer();
            var pcm = new short[VoiceJitterBuffer.FrameSamples];
            b.Push(0, frames[0], 0);
            True(!b.Pull(pcm, 0), "waits for more before starting");
            True(!b.Pull(pcm, 40), "still filling at 40 ms");
            True(b.Pull(pcm, 61), "one packet that's waited 60 ms plays anyway");
            // Talking stops: a few frames of concealment, then quiet.
            int more = 0;
            for (int k = 0; k < 20; k++) if (b.Pull(pcm, 80 + k * 20)) more++;
            Eq(b.MaxConcealed, more);
            True(!b.Playing, "quiet after they stop");
            // A burst after a stall: 40 packets at once (800 ms). Cut back to the start depth: no lasting lag.
            for (int i = 1; i < 41; i++) b.Push((ushort)i, frames[i], 1000);
            True(b.Waiting <= b.MaxPackets, $"backlog cut ({b.Waiting} waiting)");
            True(b.Dropped > 0, "old ones dropped");
            double now = 1000;
            var after = Drain(b, ref now);
            True(after.Count <= b.MaxPackets + b.MaxConcealed, $"plays at most {b.MaxPackets} more ({after.Count})");
        }),
        ("Voice: mixing applies each person's volume, mute and the voice volume, and never clips past full scale", () =>
        {
            var frames = Speech(30, amplitude: 0.2);
            float[] Run(Action<VoiceMixer> setup, params int[] speakers)
            {
                using var m = new VoiceMixer { Volume = 1 };
                setup(m);
                var all = new List<float>();
                var buf = new float[VoiceMixer.FrameSamples * 2];
                for (int k = 0; k < frames.Count + 10; k++)
                {
                    if (k < frames.Count) foreach (int s in speakers) m.Push(s, (ushort)k, frames[k], k * 20);
                    if (m.Mix(buf, k * 20)) all.AddRange(buf);
                }
                return all.ToArray();
            }
            var one = Run(_ => { }, 1);
            True(one.Length >= 30 * 960 * 2, $"30 frames mixed ({one.Length / 1920})");
            float peak = one.Max(Math.Abs);
            True(peak > 0.12 && peak < 0.3, $"a 0.2 tone plays at about 0.2 ({peak:F3})");
            var half = Run(m => m.SetGain(1, 0.5f), 1);
            var quiet = Run(m => m.Volume = 0.25f, 1);
            var two = Run(_ => { }, 1, 2);
            var muted = Run(m => m.SetMuted(2, true), 1, 2);
            for (int i = 0; i < one.Length; i += 97)
            {
                Near(one[i] * 0.5, half[i], 1e-5);
                Near(one[i] * 0.25, quiet[i], 1e-5);
                Near(one[i], muted[i], 1e-5); // the muted one adds nothing
                // Two people saying the same thing: twice as loud (still under the limiter's knee).
                Near(VoiceMixer.SoftClip(one[i] * 2), two[i], 1e-4);
            }
            // The limiter: unchanged below 0.8, smooth above, never past 1.
            Eq(0.5f, VoiceMixer.SoftClip(0.5f));
            Eq(-0.8f, VoiceMixer.SoftClip(-0.8f));
            True(VoiceMixer.SoftClip(0.9f) is > 0.85f and < 0.9f, "eased above 0.8");
            True(VoiceMixer.SoftClip(5f) <= 1f && VoiceMixer.SoftClip(-5f) >= -1f, "never past full scale");
            True(VoiceMixer.SoftClip(1.2f) > VoiceMixer.SoftClip(1.0f), "still rises");
            // Speaking lights: on while the tone plays, off once they've been quiet for a moment.
            using var lit = new VoiceMixer();
            for (int i = 0; i < 5; i++) lit.Push(3, (ushort)i, frames[i], 0);
            var b2 = new float[1920];
            for (int k = 0; k < 4; k++) lit.Mix(b2, 60 + k * 20);
            True(lit.IsTalking(3, 140), "talking while the tone plays");
            True(!lit.IsTalking(3, 2000), "not talking long after");
            True(!lit.IsTalking(1, 140), "someone who never spoke isn't talking");
        }),
        ("Voice: the host passes each guest's voice to the others (never back), and its own to everyone", () =>
        {
            using var host = StartHost(out var invite);
            var hostHeard = new List<(int slot, ushort seq)>();
            host.GuestVoice += (slot, seq, _) => { lock (hostHeard) hostHeard.Add((slot, seq)); };
            using var sam = Join(invite, "Sam");
            using var jo = Join(invite, "Jordan");
            var samHeard = new List<(byte speaker, ushort seq)>();
            var joHeard = new List<(byte speaker, ushort seq)>();
            sam.Voice += (sp, seq, _) => { lock (samHeard) samHeard.Add((sp, seq)); };
            jo.Voice += (sp, seq, _) => { lock (joHeard) joHeard.Add((sp, seq)); };
            True(WaitFor(() => jo.Roster.Count == 3 && sam.Roster.Count == 3), "both have the roster");
            Eq("Alex,Sam,Jordan", string.Join(",", jo.Roster.Select(p => p.Name)));
            Eq((byte)0, jo.Roster[0].Slot);
            var frames = Speech(10);
            for (int i = 0; i < 10; i++) { sam.SendVoice(frames[i], (ushort)(100 + i)); Thread.Sleep(2); }
            for (int i = 0; i < 10; i++) { host.SendVoice(frames[i], (ushort)i); Thread.Sleep(2); }
            True(WaitFor(() => { lock (joHeard) return joHeard.Count >= 20; }), "Jordan heard Sam and the host");
            Thread.Sleep(100);
            lock (hostHeard) { Eq(10, hostHeard.Count); True(hostHeard.All(h => h.slot == 1), "the host heard Sam as slot 1"); }
            lock (joHeard)
            {
                Eq(10, joHeard.Count(h => h.speaker == 1)); // Sam, marked with Sam's slot
                Eq(10, joHeard.Count(h => h.speaker == 0)); // the host
                True(joHeard.Where(h => h.speaker == 1).Select(h => (int)h.seq).SequenceEqual(Enumerable.Range(100, 10)), "Sam's numbers kept");
            }
            lock (samHeard)
            {
                Eq(0, samHeard.Count(h => h.speaker == 1)); // never your own voice back
                Eq(10, samHeard.Count(h => h.speaker == 0));
            }
            Eq(10L, host.VoiceReceived);
            Eq(30L, host.VoiceSent); // 10 of Sam's to Jordan, 10 of the host's to each
            // Jordan leaves: Sam's roster drops to two.
            jo.Leave();
            True(WaitFor(() => sam.Roster.Count == 2), "the roster follows who's in");
        }),
        ("Voice: a guest can't flood the host with voice", () =>
        {
            using var host = StartHost(out var invite);
            int heard = 0;
            host.GuestVoice += (_, _, _) => Interlocked.Increment(ref heard);
            using var sam = Join(invite, "Sam");
            var f = Speech(1)[0];
            for (int i = 0; i < 400; i++) sam.SendVoice(f, (ushort)i); // 8 s worth in an instant
            True(WaitFor(() => host.VoiceRefused > 0), "refused past the limit");
            Thread.Sleep(100);
            True(heard <= TogetherHost.MaxVoicePerSecond, $"at most {TogetherHost.MaxVoicePerSecond} a second got through ({heard})");
        }),
        ("Voice: voice goes out ahead of a big keyframe that's still being paced out", () =>
        {
            // The bucket lets about 3.75 MB/s through to one guest, so an 800 KB keyframe takes about a fifth of a second.
            using var host = StartHost(out var invite, maxKbps: 5_000);
            using var sam = Join(invite, "Sam");
            var sw = Stopwatch.StartNew();
            double frameAt = -1, voiceAt = -1;
            sam.Frame += _ => { if (frameAt < 0) frameAt = sw.Elapsed.TotalMilliseconds; };
            sam.Voice += (_, _, _) => { if (voiceAt < 0) voiceAt = sw.Elapsed.TotalMilliseconds; };
            var key = new byte[800_000];
            new Random(5).NextBytes(key);
            sw.Restart();
            host.SendVideo(key, true, 0);
            Thread.Sleep(15); // the keyframe is on its way, most of it still queued
            host.SendVoice(Speech(1)[0], 1);
            True(WaitFor(() => frameAt >= 0 && voiceAt >= 0, 5000), $"both arrived (frame {frameAt:F0} ms, voice {voiceAt:F0} ms)");
            True(voiceAt < frameAt, $"voice ({voiceAt:F0} ms) beat the end of the keyframe ({frameAt:F0} ms)");
            True(voiceAt < 15 + 60, $"voice wasn't held behind the video ({voiceAt:F0} ms)");
        }),
        ("Voice: host and guest talk over loopback with 10% loss each way", () =>
        {
            // The host drops a tenth of what it sends; Sam's sender drops a tenth of Sam's voice before it goes.
            using var host = StartHost(out var invite, lossPct: 10);
            using var sam = Join(invite, "Sam");
            var toHost = new List<(ushort seq, byte[] opus)>();
            var toSam = new List<(byte speaker, ushort seq, byte[] opus)>();
            var rng = new Random(11);
            using var hostVoice = new TogetherVoice((o, s) => host.SendVoice(o, s), _ => { }, playback: false);
            using var samVoice = new TogetherVoice((o, s) => { if (rng.NextDouble() >= 0.10) sam.SendVoice(o, s); }, _ => { }, playback: false);
            host.GuestVoice += (slot, seq, opus) => { lock (toHost) toHost.Add((seq, opus)); hostVoice.OnVoice(slot, seq, opus); };
            sam.Voice += (sp, seq, opus) => { lock (toSam) toSam.Add((sp, seq, opus)); samVoice.OnVoice(sp, seq, opus); };
            // Two seconds of each talking at once, a frame every 20 ms, through the real microphone path's sender.
            var samSpeech = Speech(100, hz: 520);
            var hostSpeech = Speech(100, hz: 330);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++)
            {
                while (sw.Elapsed.TotalMilliseconds < i * 20) Thread.Sleep(1);
                samVoice.OnMicFrame(samSpeech[i], Loud(i) ? 0.3f : 0);
                hostVoice.OnMicFrame(hostSpeech[i], Loud(i) ? 0.3f : 0);
            }
            Thread.Sleep(200);
            True(hostVoice.Sent == 100 && samVoice.Sent == 100, "both sent everything");
            lock (toHost) True(toHost.Count is >= 75 and < 100, $"about 90% reached the host ({toHost.Count})");
            lock (toSam) True(toSam.Count is >= 75 and < 100 && toSam.All(v => v.speaker == 0), $"about 90% of the host's reached Sam ({toSam.Count})");
            // Played back on the listener's clock: every 20 ms filled despite the loss (FEC and concealment), in order.
            foreach (var (who, got) in new[] { ("host", toHost.ToList()), ("Sam", toSam.Select(v => (v.seq, v.opus)).ToList()) })
            {
                // As they'd arrive on a steady link: frame n at n × 20 ms (the gaps are the lost ones), played as they come.
                using var b = new VoiceJitterBuffer();
                var bySeq = got.ToDictionary(v => (int)v.seq, v => v.opus);
                var pcm = new short[VoiceJitterBuffer.FrameSamples];
                var levels = new List<float>();
                double now = 0;
                for (int seq = 1; seq <= 100; seq++, now += 20)
                {
                    if (bySeq.TryGetValue(seq, out var opus)) b.Push((ushort)seq, opus, now);
                    if (b.Pull(pcm, now)) levels.Add(VoiceEncoder.Peak(pcm));
                }
                levels.AddRange(Drain(b, ref now));
                True(levels.Count >= 95, $"{who}: {levels.Count} of 100 frames played");
                True(b.Recovered > 0, $"{who}: losses rebuilt from FEC ({b.Recovered})");
                int good = Enumerable.Range(0, Math.Min(levels.Count, 100)).Count(i => !Settled(i) || (Loud(i) ? levels[i] > 0.1 : levels[i] < 0.05));
                True(good >= 95, $"{who}: the speech came out in the right shape ({good} of 100 frames)");
            }
            // Each side's voice chat took in what arrived, by the right speaker.
            True(samVoice.Received == toSam.Count && samVoice.Mixer.Buffer(0) is not null, "Sam's voice chat got the host's voice as speaker 0");
            True(hostVoice.Received == toHost.Count && hostVoice.Mixer.Buffer(1) is not null, "the host's voice chat got Sam's as slot 1");
        }),
    ];
}
