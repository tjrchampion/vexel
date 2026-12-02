using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using XStream.Core.PlayStation;
using XStream.Core.PlayStation.Testing;
using XStream.Core.Rtp;
using XStream.Core.Video;
using XStream.Core.Xbox;
using XStream.Player;

/// <summary>
/// PlayStation Remote Play: discovery, the helper pipe protocol (framing, controller frames, registration answers),
/// streams through Vexel's pretend helper (including PlayStationSession headless), and, when it has been built
/// (scripts/build-ps-helper.sh), the real vexel-ps in its --fake mode. Nothing here sends a packet to a real device.
/// </summary>
static class PlayStationTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private const string Account = "AQIDBAUGBwg="; // bytes 1..8

    private static bool Until(Func<bool> cond, int ms = 5000)
    {
        var t = System.Diagnostics.Stopwatch.StartNew();
        while (!cond()) { if (t.ElapsedMilliseconds > ms) return false; Thread.Sleep(10); }
        return true;
    }

    private static readonly PsFoundConsole FakeConsole = new(IPAddress.Loopback, PsConsoleKind.PS5, PsPower.On, "FAKE0000PS5", "Fake PS5", 997, "", "", null, null);

    private static PsRegisteredConsole Pair(Func<PsHelperClient> helper) =>
        PsRegistration.RegisterAsync(FakeConsole, Account, PsFakeHelper.Pin, helper: helper).GetAwaiter().GetResult();

    /// <summary>The real helper when it's been built for this machine, else null (those tests then say so and pass).</summary>
    private static string? RealHelper()
    {
        var p = PsHelperLocator.Find();
        if (p is null) Console.WriteLine("    (vexel-ps isn't built here: run scripts/build-ps-helper.sh to test it too)");
        return p;
    }

    private static string TestPatternFile()
    {
        var f = Path.Combine(Path.GetTempPath(), $"vexel-ps-pattern-{Guid.NewGuid():N}.h264");
        File.WriteAllBytes(f, TestPattern.Stream(20, 12, 60, 30));
        return f;
    }

    private static string? Str(JsonObject m, string k) => m[k]?.ToString();

    public static IEnumerable<(string, Action)> All =>
    [
        ("PlayStation: discovery messages build and parse (on, rest mode, running game)", () =>
        {
            var search = Encoding.ASCII.GetString(PsDiscovery.Search(PsConsoleKind.PS5));
            True(search.StartsWith("SRCH * HTTP/1.1\n") && search.Contains("device-discovery-protocol-version:00030010"), "PS5 search");
            True(Encoding.ASCII.GetString(PsDiscovery.Search(PsConsoleKind.PS4)).Contains(":00020020"), "PS4 version");
            var on = PsDiscovery.ParseReply(PsDiscovery.Reply(PsConsoleKind.PS5, PsPower.On, "ABC123", "Living room", 997, "09000000", "PPSA01", "Astro"), IPAddress.Loopback)!;
            Eq(PsConsoleKind.PS5, on.Kind); Eq(PsPower.On, on.Power); Eq("ABC123", on.HostId); Eq("Living room", on.Name);
            Eq(997, on.RequestPort); Eq("Astro", on.RunningTitle); Eq("PPSA01", on.RunningTitleId);
            var standby = PsDiscovery.ParseReply("HTTP/1.1 620 Server Standby\r\nhost-id:XYZ\r\nhost-type:PS4\r\nhost-name:Den\r\n"u8, IPAddress.Loopback)!;
            Eq(PsConsoleKind.PS4, standby.Kind); Eq(PsPower.Standby, standby.Power); Eq(null, standby.RunningTitle);
            Eq(null, PsDiscovery.ParseReply("HTTP/1.1 200 Ok\nhost-name:no id\n"u8, IPAddress.Loopback));
            Eq(null, PsDiscovery.ParseReply("SRCH * HTTP/1.1\n"u8, IPAddress.Loopback));
        }),
        ("PlayStation: a pretend console on 127.0.0.1 is found, in rest mode and then on", () =>
        {
            using var fake = new PsFakeDiscovery { Kind = PsConsoleKind.PS4, Name = "Fake PS4", HostId = "H4", Power = PsPower.Standby };
            var found = PsDiscovery.DiscoverAsync(TimeSpan.FromMilliseconds(600), fake.Address, fake.Ports).GetAwaiter().GetResult().Single();
            Eq(PsConsoleKind.PS4, found.Kind); Eq(PsPower.Standby, found.Power); Eq("Fake PS4", found.Name); Eq("H4", found.HostId);
            fake.Power = PsPower.On;
            fake.RunningTitle = "Astro Bot";
            var on = PsDiscovery.WaitUntilOnAsync(fake.Address, TimeSpan.FromSeconds(3), fake.Ports).GetAwaiter().GetResult();
            Eq(PsPower.On, on?.Power); Eq("Astro Bot", on?.RunningTitle);
            Eq(true, fake.Searches >= 2);
        }),
        ("PlayStation: account ID from a number or base64, PIN digits", () =>
        {
            Eq(Account, PsAccountId.FromNumber(0x0807060504030201));
            Eq(0x0807060504030201UL, PsAccountId.ToNumber(Account));
            Eq(Account, PsAccountId.Normalize(" 578437695752307201 ", out _));
            Eq(Account, PsAccountId.Normalize(Account, out _));
            Eq(null, PsAccountId.Normalize("", out var p1)); True(p1.Length > 0, "empty explained");
            Eq(null, PsAccountId.Normalize("99999999999999999999999", out _));
            Eq(null, PsAccountId.Normalize("AQID", out _)); // base64, but not 8 bytes
            Eq("12345678", PsRegistration.NormalizePin("1234 5678", out _));
            Eq(null, PsRegistration.NormalizePin("1234", out var p2)); True(p2.Contains("8 digits"), "pin explained");
        }),
        ("PlayStation helper protocol: frames round-trip, bad lengths and cut-off frames are caught", () =>
        {
            var ms = new MemoryStream();
            ms.Write(PsHelperProtocol.ControlFrame(PsHelperProtocol.Message("stream", ("host", "10.0.0.2"), ("fps", 60), ("skip", null))));
            var unit = new PsVideoUnit(123_456_789_012, 7, true, true, false, 3, [0, 0, 0, 1, 0x65, 0xAA]);
            ms.Write(PsHelperProtocol.Frame(PsHelperProtocol.Video, PsHelperProtocol.VideoPayload(unit)));
            ms.Write(PsHelperProtocol.Frame(PsHelperProtocol.Audio, PsHelperProtocol.AudioPayload(new PsAudioPacket(5, 9, [0xFC, 1]))));
            ms.Write(PsHelperProtocol.Frame(0x7F, [1, 2, 3])); // a kind from the future
            var bytes = ms.ToArray();
            // Length prefix: little-endian, counts the kind byte.
            Eq((uint)(bytes.Length > 0 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0), (uint)(Encoding.UTF8.GetByteCount("{\"type\":\"stream\",\"host\":\"10.0.0.2\",\"fps\":60}") + 1));
            Eq(PsHelperProtocol.Control, bytes[4]);
            var r = new MemoryStream(bytes);
            var f1 = PsHelperProtocol.ReadFrameAsync(r).GetAwaiter().GetResult()!.Value;
            var j = (JsonObject)JsonNode.Parse(f1.payload)!;
            Eq("stream", Str(j, "type")); Eq("10.0.0.2", Str(j, "host")); Eq(60, (int?)j["fps"]); Eq(false, j.ContainsKey("skip"));
            var f2 = PsHelperProtocol.ReadFrameAsync(r).GetAwaiter().GetResult()!.Value;
            Eq(PsHelperProtocol.Video, f2.kind);
            var v = PsHelperProtocol.ParseVideo(f2.payload)!;
            Eq(unit.TimeUs, v.TimeUs); Eq(7u, v.Seq); Eq(true, v.Keyframe); Eq(true, v.Recovered); Eq(false, v.Hevc); Eq(3, v.FramesLost);
            True(v.Data.AsSpan().SequenceEqual(unit.Data), "access unit bytes");
            var a = PsHelperProtocol.ParseAudio(PsHelperProtocol.ReadFrameAsync(r).GetAwaiter().GetResult()!.Value.payload)!;
            Eq(5UL, a.TimeUs); Eq(9u, a.Seq); Eq(2, a.Data.Length);
            Eq((byte)0x7F, PsHelperProtocol.ReadFrameAsync(r).GetAwaiter().GetResult()!.Value.kind);
            Eq(null, PsHelperProtocol.ReadFrameAsync(r).GetAwaiter().GetResult()); // end of stream
            Eq(null, PsHelperProtocol.ReadFrameAsync(new MemoryStream(bytes[..10])).GetAwaiter().GetResult()); // cut off
            foreach (uint bad in new uint[] { 0, PsHelperProtocol.MaxFrame + 1 })
            {
                var b = new byte[8];
                BinaryPrimitives.WriteUInt32LittleEndian(b, bad);
                try { PsHelperProtocol.ReadFrameAsync(new MemoryStream(b)).GetAwaiter().GetResult(); throw new Exception("bad length accepted: " + bad); }
                catch (InvalidDataException) { }
            }
            Eq(null, PsHelperProtocol.ParseVideo(new byte[PsHelperProtocol.VideoHeader - 1]));
        }),
        ("PlayStation helper protocol: controller frames (Xbox layout and DualSense extras) have the documented layout", () =>
        {
            var idle = PsInputMap.From(new GamepadState(0, GamepadButtons.None, 0, 0, 0, 0, 0, 0));
            Eq(PsButtons.None, idle.Buttons); Eq((short)0, idle.LeftX); Eq((short)0, idle.RightY); Eq(false, idle.Touch0.Down);
            var s = PsInputMap.From(new GamepadState(0, GamepadButtons.A | GamepadButtons.Y | GamepadButtons.Menu | GamepadButtons.Nexus | GamepadButtons.DPadLeft,
                1, 1, -1, -1, 1, 0.5f));
            Eq(PsButtons.Cross | PsButtons.Triangle | PsButtons.Options | PsButtons.PS | PsButtons.Left, s.Buttons);
            Eq((short)32767, s.LeftX); Eq((short)-32767, s.LeftY);   // stick up is negative on a PlayStation pad
            Eq((short)-32767, s.RightX); Eq((short)32767, s.RightY);
            Eq((byte)255, s.L2); Eq((byte)128, s.R2);
            var view = PsInputMap.From(new GamepadState(0, GamepadButtons.View, 0, 0, 0, 0, 0, 0));
            Eq(PsButtons.Touchpad, view.Buttons); True(view.Touch0.Down && view.Touch0.X == 32768 && view.Touch0.Y == 32768, "a finger in the middle");
            Eq(PsButtons.Create, PsInputMap.From(new GamepadState(0, GamepadButtons.View | GamepadButtons.LeftShoulder, 0, 0, 0, 0, 0, 0)).Buttons);
            var ds = PsInputMap.From(new GamepadState(0, GamepadButtons.B, 0, 0, 0, 0, 0, 0),
                new XStream.Core.Input.PadExtras(0, 0, 0, false, XStream.Core.Input.PadKind.PlayStation, CreateButton: true, TouchpadClick: true,
                    Finger0: new XStream.Core.Input.PadFinger(true, 1, 0), Finger1: new XStream.Core.Input.PadFinger(true, 0.5f, 1)));
            Eq(PsButtons.Circle | PsButtons.Create | PsButtons.Touchpad, ds.Buttons);
            Eq(new PsTouch(true, 65535, 0), ds.Touch0); Eq(new PsTouch(true, 32768, 65535), ds.Touch1);

            var b = PsHelperProtocol.Pad(s);
            Eq(PsHelperProtocol.PadSize, b.Length);
            Eq((uint)s.Buttons, BinaryPrimitives.ReadUInt32LittleEndian(b));
            Eq((short)32767, BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(4)));
            Eq((short)-32767, BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(6)));
            Eq((byte)255, b[12]); Eq((byte)128, b[13]); Eq((byte)0, b[14]); Eq((byte)0, b[26]);
            var tb = PsHelperProtocol.Pad(ds);
            Eq((byte)1, tb[14]); Eq((ushort)65535, BinaryPrimitives.ReadUInt16LittleEndian(tb.AsSpan(16)));
            Eq((byte)1, tb[20]); Eq((ushort)65535, BinaryPrimitives.ReadUInt16LittleEndian(tb.AsSpan(24)));
            Eq(s, PsHelperProtocol.ParsePad(b)); Eq(ds, PsHelperProtocol.ParsePad(tb));
            var m = PsHelperProtocol.Pad(s, (1.5f, 0, 0, 0, 0, 1));
            Eq(PsHelperProtocol.PadWithMotionSize, m.Length); Eq((byte)1, m[26]);
            Eq(1.5f, BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(30))); Eq(1f, BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(50)));
            Eq(null, PsHelperProtocol.ParsePad(new byte[29]));
        }),
        ("PlayStation helper protocol: the register request, and the registered answer becomes a pairing", () =>
        {
            var req = PsRegistration.Request(FakeConsole, "578437695752307201", "12345678");
            Eq("register", Str(req, "type")); Eq("127.0.0.1", Str(req, "host")); Eq("ps5", Str(req, "console"));
            Eq(Account, Str(req, "account_id")); Eq("12345678", Str(req, "pin"));
            var answer = (JsonObject)JsonNode.Parse("""
                {"type":"registered","console":"ps5","target":1000100,"nickname":"Den PS5","mac":"020000000005",
                 "regist_key":"6131623263336434000000000000ABCD","rp_key":"101112131415161718191a1b1c1d1e1f","rp_key_type":0}
                """)!;
            var reg = PsRegistration.FromRegistered(answer, FakeConsole);
            Eq("FAKE0000PS5", reg.HostId); Eq("Den PS5", reg.Name); Eq(PsConsoleKind.PS5, reg.Kind); Eq("127.0.0.1", reg.Address);
            Eq("6131623263336434000000000000abcd", reg.RegistKey); Eq("101112131415161718191a1b1c1d1e1f", reg.RpKey);
            Eq(1000100, reg.Target); Eq("020000000005", reg.Mac); Eq("0", reg.RpKeyType);
            answer["nickname"] = "";
            answer["console"] = "ps4";
            var plain = PsRegistration.FromRegistered(answer, FakeConsole);
            Eq("Fake PS5", plain.Name); Eq(PsConsoleKind.PS4, plain.Kind);
            foreach (var (k, v) in new[] { ("rp_key", "1234"), ("regist_key", "zz"), ("rp_key", null as string) })
            {
                var broken = (JsonObject)answer.DeepClone();
                broken[k] = v;
                try { PsRegistration.FromRegistered(broken, FakeConsole); throw new Exception("accepted a broken " + k); }
                catch (PsException e) { True(e.Message.Contains("incomplete"), e.Message); }
            }
        }),
        ("PlayStation: paired consoles are saved and found by id, address or name", () =>
        {
            var path = Path.Combine(Path.GetTempPath(), $"vexel-ps-{Guid.NewGuid():N}.json");
            try
            {
                var c = new PsRegisteredConsole { HostId = "H1", Name = "Den PS5", Kind = PsConsoleKind.PS5, Address = "10.0.0.5", RegistKey = "abcd1234", RpKey = "00", Target = 1000100 };
                new PsStore { AccountId = Account }.With(c).With(c with { Name = "Den" }).Save(path);
                var s = PsStore.Load(path);
                Eq(Account, s.AccountId); Eq(1, s.Consoles.Count); Eq("Den", s.Consoles[0].Name); Eq(PsConsoleKind.PS5, s.Consoles[0].Kind);
                Eq(1000100, s.Consoles[0].Target);
                Eq("H1", s.Find("10.0.0.5")?.HostId); Eq("H1", s.Find("den")?.HostId); Eq(0, s.Without("h1").Consoles.Count);
                Eq(32, s.DeviceId.Length);
            }
            finally { File.Delete(path); }
        }),
        ("PlayStation: without the helper, pairing and streaming say it isn't installed", () =>
        {
            var old = Environment.GetEnvironmentVariable("XSTREAM_PS_HELPER");
            var oldFake = Environment.GetEnvironmentVariable("XSTREAM_PS_FAKE");
            try
            {
                Environment.SetEnvironmentVariable("XSTREAM_PS_HELPER", Path.Combine(Path.GetTempPath(), "no-such-vexel-ps"));
                Environment.SetEnvironmentVariable("XSTREAM_PS_FAKE", null);
                Eq(null, PsHelperLocator.Find()); Eq(false, PsHelperLocator.Available);
                try { PsRegistration.RegisterAsync(FakeConsole, Account, "12345678").GetAwaiter().GetResult(); throw new Exception("paired without a helper"); }
                catch (PsHelperMissingException e) { True(e.Message.Contains("helper isn't installed"), e.Message); }
                using var s = new PsStream();
                try
                {
                    s.ConnectAsync(IPAddress.Loopback, new PsRegisteredConsole { HostId = "x", Name = "x", RegistKey = "", RpKey = "" }, new PsStreamOptions()).GetAwaiter().GetResult();
                    throw new Exception("streamed without a helper");
                }
                catch (PsHelperMissingException) { }
                // XSTREAM_PS_FAKE=1 without the program: Vexel's own pretend helper stands in.
                Environment.SetEnvironmentVariable("XSTREAM_PS_FAKE", "1");
                Eq(true, PsHelperLocator.Available);
                using var c = PsHelperClient.Start();
                Eq(true, (bool?)c.WaitReadyAsync().GetAwaiter().GetResult()["fake"]);
            }
            finally
            {
                Environment.SetEnvironmentVariable("XSTREAM_PS_HELPER", old);
                Environment.SetEnvironmentVariable("XSTREAM_PS_FAKE", oldFake);
            }
        }),
        ("PlayStation: pairing through the helper refuses a wrong PIN, pairs, and wakes", () =>
        {
            try { PsRegistration.RegisterAsync(FakeConsole, Account, "11112222", helper: PsFakeHelper.Connect).GetAwaiter().GetResult(); throw new Exception("wrong PIN accepted"); }
            catch (PsException e) { True(e.Message.Contains("didn't accept"), e.Message); }
            var lines = new List<string>();
            var reg = PsRegistration.RegisterAsync(FakeConsole, Account, PsFakeHelper.Pin, lines.Add, PsFakeHelper.Connect).GetAwaiter().GetResult();
            Eq(PsFakeHelper.RegistKey, reg.RegistKey); Eq(PsFakeHelper.RpKey, reg.RpKey); Eq("Fake PS5", reg.Name); Eq("020000000005", reg.Mac);
            True(lines.Contains("Paired") && !string.Join(" ", lines).Contains(Account), "progress, never the account ID: " + string.Join(" | ", lines));
            PsRemote.WakeAsync(IPAddress.Loopback, reg, PsFakeHelper.Connect).GetAwaiter().GetResult();
        }),
        ("PlayStation: a stream through the helper: H.264, Opus, input, rumble, keyframe request, stats, rest mode", () =>
        {
            var reg = Pair(PsFakeHelper.Connect);
            PsFakeHelper? fake = null;
            using var s = new PsStream();
            int frames = 0, keyframes = 0, audio = 0; float rumble = 0; string? ended = null; bool failed = true;
            byte[]? firstFrame = null; uint lastTs = 0; bool tsUp = true;
            s.Frame += (d, ts, key) =>
            {
                if (Interlocked.Increment(ref frames) == 1) firstFrame = d; else if (ts < lastTs) tsUp = false;
                lastTs = ts;
                if (key) Interlocked.Increment(ref keyframes);
            };
            s.Audio += (_, _) => Interlocked.Increment(ref audio);
            s.Rumble += (l, _) => rumble = l;
            s.Ended += (why, bad) => { ended = why; failed = bad; };
            s.ConnectAsync(IPAddress.Loopback, reg, new PsStreamOptions { Width = 1280, Height = 720, Fps = 60 }, () => PsFakeHelper.Connect(out fake)).GetAwaiter().GetResult();
            Eq(320, (int?)s.Info!["width"]); Eq("h264", Str(s.Info!, "codec"));
            True(Until(() => frames >= 20 && audio >= 10), $"frames {frames}, audio {audio}");
            True(keyframes >= 1 && PsStream.IsKeyframe(firstFrame!), "starts with a keyframe");
            True(H264Format.FromAccessUnit(firstFrame!) is { Width: 320 }, "the first unit is real H.264");
            True(tsUp, "timestamps go forward");
            s.SendInput(PsInputMap.From(new GamepadState(0, GamepadButtons.A, 0, 1, 0, 0, 0, 0)));
            True(Until(() => fake!.Pads.Any(p => p.Buttons == PsButtons.Cross && p.LeftY == -32767)), "the helper got Cross and stick up");
            True(Until(() => rumble > 0.75f), "rumble came back");
            s.RequestKeyframe(); s.RequestKeyframe(); // the second is too soon and isn't sent
            True(Until(() => fake!.KeyframeRequests == 1), "keyframe asked for once");
            Thread.Sleep(1100);
            var st = s.TakeStats();
            True(st.Frames >= 20 && st.FramesLost == 0 && st.AudioPackets >= 10 && st.Kbps > 0, $"stats {st}");
            s.Standby();
            True(Until(() => ended is not null), "rest mode ends the stream");
            True(ended!.Contains("ended the session") && !failed, $"{ended} (failed {failed})");
        }),
        ("PlayStation: a refused session and a helper that dies are reported, not hung on", () =>
        {
            var reg = Pair(PsFakeHelper.Connect);
            using (var s = new PsStream())
            {
                try
                {
                    s.ConnectAsync(IPAddress.Loopback, reg with { RpKey = new string('0', 32) }, new PsStreamOptions(), PsFakeHelper.Connect).GetAwaiter().GetResult();
                    throw new Exception("connected with the wrong keys");
                }
                catch (PsException e) { True(e.Message.Contains("refused the session"), e.Message); }
            }
            // A "helper" that says ready and connected, then exits.
            var toHelper = new AnonymousPipeServerStream(PipeDirection.Out);
            var helperIn = new AnonymousPipeClientStream(PipeDirection.In, toHelper.ClientSafePipeHandle);
            var fromHelper = new AnonymousPipeServerStream(PipeDirection.In);
            var helperOut = new AnonymousPipeClientStream(PipeDirection.Out, fromHelper.ClientSafePipeHandle);
            _ = Task.Run(async () =>
            {
                helperOut.Write(PsHelperProtocol.ControlFrame(PsHelperProtocol.Message("ready", ("protocol", 1))));
                await PsHelperProtocol.ReadFrameAsync(helperIn); // "stream"
                helperOut.Write(PsHelperProtocol.ControlFrame(PsHelperProtocol.Message("connected", ("width", 1920))));
                await Task.Delay(200);
                helperOut.Dispose(); helperIn.Dispose();
            });
            using var dying = new PsStream();
            string? why = null; bool bad = false;
            dying.Ended += (w, b) => { why = w; bad = b; };
            dying.ConnectAsync(IPAddress.Loopback, reg, new PsStreamOptions(), () => new PsHelperClient(toHelper, fromHelper)).GetAwaiter().GetResult();
            True(Until(() => why is not null), "ended when the helper went away");
            True(bad && why!.Contains("helper"), $"{why} (failed {bad})");
        }),
        ("PlayStation: PlayStationSession streams headless end to end through the helper", () =>
        {
            var reg = Pair(PsFakeHelper.Connect);
            var session = new PlayStationSession();
            var stages = new List<PlayerStage>();
            long frames = 0;
            session.StageChanged += (st, _) => { lock (stages) stages.Add(st); };
            session.StreamStats += st => Interlocked.Exchange(ref frames, st.Frames);
            int code = -1;
            var t = new Thread(() => code = session.Run(new PlayStationOptions
            {
                Console = reg, Address = IPAddress.Loopback, AccountId = Account, Headless = true, Wake = false, Helper = PsFakeHelper.Connect,
            }));
            t.Start();
            True(Until(() => Interlocked.Read(ref frames) >= 30, 8000), $"frames {frames}");
            session.Stop();
            True(t.Join(8000), "the session ended");
            Eq(0, code);
            lock (stages)
            {
                True(stages.Contains(PlayerStage.Connecting) && stages.Contains(PlayerStage.Streaming), string.Join(",", stages));
                Eq(PlayerStage.Ended, stages[^1]);
            }
        }),
        ("PlayStation: vexel-ps itself passes its self-test and, as a pretend console, pairs and streams real H.264", () =>
        {
            if (RealHelper() is not { } exe) return;
            var self = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--self-test") { RedirectStandardError = true, UseShellExecute = false })!;
            var report = self.StandardError.ReadToEnd();
            self.WaitForExit();
            Eq(0, self.ExitCode);
            True(report.Contains("self-test passed") && report.Contains("key exchange agrees"), report);

            var video = TestPatternFile();
            try
            {
                Func<PsHelperClient> helper = () => PsHelperClient.Start(fake: true, fakeVideo: video, path: exe);
                using (var c = helper())
                {
                    var ready = c.WaitReadyAsync().GetAwaiter().GetResult();
                    Eq(PsHelperProtocol.Version, (int?)ready["protocol"]); Eq(true, (bool?)ready["fake"]);
                    True(Str(ready, "license")!.Contains("AGPL") && Str(ready, "chiaki")!.Length == 40, ready.ToJsonString());
                    // Malformed input is answered, not fatal.
                    var err = c.WaitFor(m => PsHelperClient.TypeOf(m) == "error", TimeSpan.FromSeconds(5), "no error");
                    c.Send("dance");
                    Eq("unknown_command", Str(err.GetAwaiter().GetResult(), "code"));
                }
                try { PsRegistration.RegisterAsync(FakeConsole, Account, "11112222", helper: helper).GetAwaiter().GetResult(); throw new Exception("wrong PIN accepted"); }
                catch (PsException e) { True(e.Message.Contains("didn't accept"), e.Message); }
                var reg = Pair(helper);
                Eq(PsFakeHelper.RegistKey, reg.RegistKey); Eq(PsFakeHelper.RpKey, reg.RpKey); Eq(1000100, reg.Target);
                PsRemote.WakeAsync(IPAddress.Loopback, reg, helper).GetAwaiter().GetResult();

                PsHelperClient? client = null;
                JsonObject? fakeReport = null;
                var s = new PsStream();
                int frames = 0, audio = 0, decodable = 0; float rumble = 0;
                s.Frame += (d, _, key) => { Interlocked.Increment(ref frames); if (key && H264Format.FromAccessUnit(d) is { Width: 320, Height: 192 }) Interlocked.Increment(ref decodable); };
                s.Audio += (_, _) => Interlocked.Increment(ref audio);
                s.Rumble += (l, _) => rumble = l;
                s.ConnectAsync(IPAddress.Loopback, reg, new PsStreamOptions { Fps = 60 }, () =>
                {
                    client = helper();
                    client.Message += m => { if (PsHelperClient.TypeOf(m) == "fake_report") fakeReport = m; };
                    return client;
                }).GetAwaiter().GetResult();
                True(Until(() => frames >= 60 && audio >= 20), $"frames {frames}, audio {audio}");
                True(decodable >= 1, "keyframes are the real test pattern");
                s.SendInput(PsInputMap.From(new GamepadState(0, GamepadButtons.A, 0, 0, 0, 0, 0, 0)));
                s.SendInput(PsInputMap.From(new GamepadState(0, GamepadButtons.A | GamepadButtons.B, 0, 0, 0, 0, 0, 0)));
                True(Until(() => rumble > 0.75f), "Cross down: rumble came back from the helper");
                s.RequestKeyframe();
                s.Dispose();
                True(Until(() => fakeReport is not null), "fake_report after stop");
                Eq(2, (int?)fakeReport!["pads"]); Eq((int)(PsButtons.Cross | PsButtons.Circle), (int?)fakeReport["last_buttons"]);
                Eq(1, (int?)fakeReport["keyframe_requests"]);
                True(Until(() => client!.IsClosed), "helper closed"); // a moment after its last report
            }
            finally { File.Delete(video); }
        }),
        ("PlayStation: PlayStationSession headless through vexel-ps --fake", () =>
        {
            if (RealHelper() is not { } exe) return;
            var reg = Pair(() => PsHelperClient.Start(fake: true, path: exe));
            var session = new PlayStationSession();
            long frames = 0;
            session.StreamStats += st => Interlocked.Exchange(ref frames, st.Frames);
            int code = -1;
            var t = new Thread(() => code = session.Run(new PlayStationOptions
            {
                Console = reg, Address = IPAddress.Loopback, Headless = true, Wake = false, Helper = () => PsHelperClient.Start(fake: true, path: exe),
            }));
            t.Start();
            True(Until(() => Interlocked.Read(ref frames) >= 30, 8000), $"frames {frames}");
            session.Stop();
            True(t.Join(8000), "the session ended");
            Eq(0, code);
        }),
    ];
}
