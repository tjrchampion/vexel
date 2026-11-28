using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using XStream.Core.Pc;
using XStream.Core.Xbox;

/// <summary>PC streaming (GameStream / Sunshine): FEC, reassembly, pairing crypto, XML, ENet, input, and a loopback session against the fake host.</summary>
static class PcTests
{
    private static void Eq<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"expected {expected}, got {actual}");
    }
    private static void True(bool c, string what) { if (!c) throw new Exception("expected true: " + what); }

    private static string TempRoot()
    {
        var d = Path.Combine(Path.GetTempPath(), "vexel-pc-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static byte[] Frame(int size, int seed)
    {
        var r = new Random(seed);
        var d = new byte[size];
        r.NextBytes(d);
        d[0] = 0; d[1] = 0; d[2] = 0; d[3] = 1; d[4] = 0x41; // a P slice, Annex-B
        d[^1] = 0x80; // never ends in zeros (the assembler trims padding only by the length field here)
        return d;
    }

    public static IEnumerable<(string, Action)> All =>
    [
        ("PC: Max asks for the screen's own size and refresh (4K and 120 Hz caps, Retina, 720p floor)", () =>
        {
            var s = new XStream.Core.Config.AppSettings { Resolution = StreamResolution.Max };
            var o = XStream.Player.PcSession.LaunchFor(s, (2560, 1440, 144));
            Eq((2560, 1440, 120), (o.Width, o.Height, o.Fps));
            o = XStream.Player.PcSession.LaunchFor(s, (3024, 1964, 120)); // 14" MacBook Pro panel
            Eq((3024, 1964, 60), (o.Width, o.Height, o.Fps)); // bigger than 1440p: 60
            o = XStream.Player.PcSession.LaunchFor(s, (5120, 2880, 60)); // 5K: scaled down to 4K's worth, same shape
            True(o.Width * o.Height <= 3840 * 2160 && Math.Abs(o.Width / (double)o.Height - 16 / 9.0) < 0.01 && o.Fps == 60, $"{o.Width}x{o.Height}@{o.Fps}");
            o = XStream.Player.PcSession.LaunchFor(s, (3840, 2160, 120));
            Eq((3840, 2160, 60), (o.Width, o.Height, o.Fps));
            o = XStream.Player.PcSession.LaunchFor(s, (1280, 800, 60)); // Steam Deck
            Eq((1280, 800, 60), (o.Width, o.Height, o.Fps));
            Eq((1920, 1080, 60), (XStream.Player.PcSession.LaunchFor(s).Width, XStream.Player.PcSession.LaunchFor(s).Height, XStream.Player.PcSession.LaunchFor(s).Fps));
            s = new XStream.Core.Config.AppSettings { Resolution = StreamResolution.R720 };
            o = XStream.Player.PcSession.LaunchFor(s, (2560, 1440, 144));
            Eq((1280, 720), (o.Width, o.Height));
        }),
        ("PC: Reed-Solomon rebuilds any lost data shards from parity", () =>
        {
            var rnd = new Random(7);
            foreach (var (d, p) in new[] { (4, 2), (10, 3), (1, 1), (60, 12), (200, 50) })
            {
                var rs = new ReedSolomon(d, p);
                var shards = new byte[d + p][];
                for (int i = 0; i < d + p; i++) { shards[i] = new byte[100]; if (i < d) rnd.NextBytes(shards[i]); }
                rs.Encode(shards);
                var original = shards.Take(d).Select(s => (byte[])s.Clone()).ToArray();
                var damaged = shards.Select(s => (byte[]?)s.Clone()).ToArray();
                // Lose p shards, data ones first.
                var lose = Enumerable.Range(0, d + p).OrderBy(_ => rnd.Next()).Take(p).ToList();
                foreach (var i in lose) damaged[i] = null;
                True(rs.Reconstruct(damaged), $"{d}+{p} rebuilt");
                for (int i = 0; i < d; i++) True(damaged[i]!.AsSpan().SequenceEqual(original[i]), $"shard {i} of {d}+{p}");
                if (d > 1) True(!rs.Reconstruct(shards.Select((s, i) => i < p + 1 ? null : (byte[]?)s).ToArray()), "too few shards fails");
            }
            // The field: x^8 = x^4 + x^3 + x^2 + 1 (0x11D), and the Cauchy parity rows 1/((P+i) xor j).
            Eq((byte)0x1D, ReedSolomon.Mul(0x80, 0x02));
            Eq((byte)1, ReedSolomon.Mul(0x53, ReedSolomon.Inv(0x53)));
            var one = new ReedSolomon(2, 1);
            var sh = new[] { new byte[] { 1 }, new byte[] { 0 }, new byte[1] };
            one.Encode(sh);
            Eq(ReedSolomon.Inv(1), sh[2][0]); // parity 0 = d0 * 1/((1+0) xor 0)
            Eq(3, ReedSolomon.ParityFor(11, 20)); Eq(2, ReedSolomon.ParityFor(10, 20)); // rounded up
        }),
        ("PC: video packets reassemble into frames, a lost packet comes back from FEC", () =>
        {
            var asm = new PcVideoAssembler();
            var got = new List<PcFrame>();
            asm.Output = got.Add;
            ushort seq = 0; uint idx = 0;
            var key = Frame(5000, 1); key[4] = 0x65;
            var p1 = PcVideoPacket.Packetize(key, 1, true, 1024, 20, ref seq, ref idx, 1500);
            Eq(5 + 1, p1.Count); // 5008 bytes in 1 KB shards, 20% parity
            var h = PcVideoPacket.Parse(p1[2])!.Value;
            Eq(2, h.ShardIndex); Eq(5, h.DataShards); Eq(20, h.FecPercent); Eq(1u, h.FrameIndex);
            Eq(PcVideoPacket.FlagSof | PcVideoPacket.FlagPicture, (int)PcVideoPacket.Parse(p1[0])!.Value.Flags);
            Eq(PcVideoPacket.FlagEof | PcVideoPacket.FlagPicture, (int)PcVideoPacket.Parse(p1[4])!.Value.Flags);
            Eq(0, (int)PcVideoPacket.Parse(p1[5])!.Value.Flags);
            foreach (var p in p1.Where((_, i) => i != 3)) asm.Add(p, 0); // shard 3 lost
            Eq(1, got.Count);
            True(got[0].Keyframe, "keyframe by frame type");
            True(got[0].Data.AsSpan().SequenceEqual(key), "exact bytes back (frame header and padding gone)");
            Eq(1L, asm.Recovered);
            // Reordered packets of the next frame still make it.
            var p2 = PcVideoPacket.Packetize(Frame(3000, 2), 2, false, 1024, 20, ref seq, ref idx, 3000);
            foreach (var p in p2.AsEnumerable().Reverse()) asm.Add(p, 1);
            Eq(2, got.Count);
            True(got[1].Data.AsSpan().SequenceEqual(Frame(3000, 2)), "frame 2 bytes");
        }),
        ("PC: a frame FEC can't save is lost: picture freezes until a keyframe, and one is asked for", () =>
        {
            var asm = new PcVideoAssembler();
            var got = new List<PcFrame>();
            asm.Output = got.Add;
            ushort seq = 0; uint idx = 0;
            var key = Frame(2000, 3); key[4] = 0x65;
            foreach (var p in PcVideoPacket.Packetize(key, 1, true, 1024, 20, ref seq, ref idx, 0)) asm.Add(p, 0);
            var lost = PcVideoPacket.Packetize(Frame(4000, 4), 2, false, 1024, 20, ref seq, ref idx, 0);
            foreach (var p in lost.Skip(2)) asm.Add(p, 0); // two of four data shards gone, one parity: can't rebuild
            foreach (var p in PcVideoPacket.Packetize(Frame(4000, 5), 3, false, 1024, 20, ref seq, ref idx, 0)) asm.Add(p, 0);
            Eq(1, got.Count); // frame 3 refers to the lost frame 2: held back
            Eq(1L, asm.FramesLost);
            True(asm.TakeKeyframeRequest(), "keyframe asked for");
            var key2 = Frame(2000, 6); key2[4] = 0x65;
            foreach (var p in PcVideoPacket.Packetize(key2, 4, true, 1024, 20, ref seq, ref idx, 0)) asm.Add(p, 0);
            Eq(2, got.Count);
            Eq(4u, got[1].FrameIndex);
            // A whole frame that never arrived (index gap) counts as lost too.
            foreach (var p in PcVideoPacket.Packetize(Frame(900, 7), 6, false, 1024, 20, ref seq, ref idx, 0)) asm.Add(p, 0);
            Eq(2, got.Count);
            Eq(2L, asm.FramesLost);
        }),
        ("PC: big frames split into FEC blocks, each rebuilt on its own", () =>
        {
            var asm = new PcVideoAssembler();
            var got = new List<PcFrame>();
            asm.Output = got.Add;
            ushort seq = 0; uint idx = 0;
            var big = Frame(40_000, 8); big[4] = 0x65;
            var ps = PcVideoPacket.Packetize(big, 1, true, 1024, 20, ref seq, ref idx, 0, maxDataPerBlock: 16);
            var blocks = ps.Select(p => PcVideoPacket.Parse(p)!.Value).GroupBy(h => h.Block).ToList();
            Eq(3, blocks.Count);
            True(blocks.All(b => b.First().LastBlock == 2), "last block index in every packet");
            // Lose the first data shard of every block.
            foreach (var p in ps) { var h = PcVideoPacket.Parse(p)!.Value; if (h.ShardIndex != 0) asm.Add(p, 0); }
            Eq(1, got.Count);
            True(got[0].Data.AsSpan().SequenceEqual(big), "40 KB frame intact");
            Eq(3L, asm.Recovered);
        }),
        ("PC: audio decrypts, and audio FEC rebuilds a lost packet", () =>
        {
            var key = RandomNumberGenerator.GetBytes(16);
            int keyId = 123456;
            var rx = new PcAudioReceiver(key, keyId);
            var got = new List<(byte[], ushort)>();
            rx.Output = (o, s) => got.Add((o, s));
            var opus = Enumerable.Range(0, 8).Select(i => Enumerable.Repeat((byte)(i + 1), 60).ToArray()).ToArray();
            var sent = new List<byte[]>();
            for (ushort s = 0; s < 8; s++) sent.Add(PcAudioPacket.Encrypt(key, keyId, s, opus[s]));
            Eq(64, sent[0].Length); // 60 bytes + PKCS#7 padding
            for (ushort s = 0; s < 8; s++)
            {
                if (s != 2) rx.Add(PcAudioPacket.Rtp(97, s, s * 240u, 0, sent[s]));
                if (s % 4 == 3)
                    foreach (var f in PcAudioPacket.Fec(sent.Skip(s - 3).Take(4).ToArray(), (ushort)(s - 3), (uint)(s - 3) * 240u, 0, (ushort)(100 + s)))
                        rx.Add(f);
            }
            Eq(8, got.Count);
            Eq(1L, rx.Recovered);
            var two = got.Single(g => g.Item2 == 2);
            True(two.Item1.AsSpan().SequenceEqual(opus[2]), "rebuilt packet decrypts to the original");
            // IV = big-endian (keyid + seq), then zeros.
            var iv = PcAudioPacket.Iv(0x01020304, 0x0010);
            True(iv.AsSpan(0, 4).SequenceEqual(new byte[] { 1, 2, 3, 0x14 }) && iv.Skip(4).All(b => b == 0), "IV layout");
        }),
        ("PC: pairing crypto: right PIN pairs both certificates, wrong PIN is caught", () =>
        {
            var (spem, skey) = PcIdentity.Create("Host");
            var hostKey = RSA.Create(); hostKey.ImportFromPem(skey);
            var hostCert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(spem);
            var client = PcIdentity.LoadOrCreate(TempRoot());
            foreach (var (pin, typed, expect) in new[] { ("1234", "1234", true), ("1234", "4321", false) })
            {
                var server = new PcPairingServer(hostCert, hostKey, typed);
                var salt = RandomNumberGenerator.GetBytes(16);
                var aes = PcPairing.DeriveKey(salt, pin);
                var gotCert = PcPairing.CertFromHexPem(server.GetServerCert(PcPairing.Hex(salt), PcPairing.Hex(System.Text.Encoding.UTF8.GetBytes(client.CertificatePem))));
                True(gotCert.RawData.AsSpan().SequenceEqual(hostCert.RawData), "host certificate handed over");
                var challenge = RandomNumberGenerator.GetBytes(16);
                var resp = PcPairing.Decrypt(aes, PcPairing.Unhex(server.ClientChallenge(PcPairing.Hex(PcPairing.Encrypt(aes, challenge)))));
                Eq(48, resp.Length);
                var secret = RandomNumberGenerator.GetBytes(16);
                var hash = PcPairing.Hash(true, resp[32..48], PcIdentity.Signature(client.Certificate), secret);
                var ps = PcPairing.Unhex(server.ServerChallengeResponse(PcPairing.Hex(PcPairing.Encrypt(aes, hash))));
                True(PcPairing.Verify(hostCert, ps[..16], ps[16..]), "host secret is signed by the host");
                bool pinMatches = resp[..32].AsSpan().SequenceEqual(PcPairing.Hash(true, challenge, PcIdentity.Signature(hostCert), ps[..16]));
                Eq(expect, pinMatches);
                Eq(expect, server.ClientPairingSecret(PcPairing.Hex([.. secret, .. PcPairing.Sign(client.Key, secret)])));
            }
            Eq(256, PcIdentity.Signature(hostCert).Length); // RSA-2048 signature
            // Key: first 16 bytes of SHA-256(salt || PIN).
            var s16 = new byte[16];
            Eq(PcPairing.Hex(SHA256.HashData([.. s16, .. "0042"u8.ToArray()])[..16]), PcPairing.Hex(PcPairing.DeriveKey(s16, "0042")));
            True(PcPairing.NewPin() is { Length: 4 } p4 && p4.All(char.IsDigit), "4-digit PIN");
        }),
        ("PC: serverinfo, applist and launch XML parse (Sunshine-style answers)", () =>
        {
            var info = GameStreamXml.ParseServerInfo("""
                <?xml version="1.0" encoding="utf-8"?>
                <root status_code="200"><hostname>GAMING-PC</hostname><appversion>7.1.431.-1</appversion><GfeVersion>3.23.0.74</GfeVersion>
                <uniqueid>4D8E6C0B-1C3A-4D3B-9C8A-1E2F3A4B5C6D</uniqueid><HttpsPort>47984</HttpsPort><ExternalPort>47989</ExternalPort>
                <MaxLumaPixelsHEVC>1869449984</MaxLumaPixelsHEVC><mac>a1:b2:c3:d4:e5:f6</mac><LocalIP>192.168.1.20</LocalIP>
                <ServerCodecModeSupport>259</ServerCodecModeSupport><SupportedDisplayMode><DisplayMode><Width>1920</Width></DisplayMode></SupportedDisplayMode>
                <PairStatus>1</PairStatus><currentgame>881448767</currentgame><state>SUNSHINE_SERVER_BUSY</state></root>
                """);
            Eq("GAMING-PC", info.HostName); Eq(7, info.MajorVersion); Eq(47984, info.HttpsPort); Eq(true, info.Paired);
            Eq(881448767, info.CurrentGame); Eq(true, info.Busy); Eq("a1:b2:c3:d4:e5:f6", info.Mac); Eq(259, info.CodecModeSupport);
            var apps = GameStreamXml.ParseAppList("<root status_code=\"200\"><App><IsHdrSupported>1</IsHdrSupported><AppTitle>Desktop</AppTitle><ID>881448767</ID></App>" +
                                                  "<App><AppTitle>Steam Big Picture</AppTitle><ID>1093255277</ID></App><App><AppTitle>No id</AppTitle></App></root>");
            Eq(2, apps.Count); Eq("Desktop", apps[0].Title); Eq(true, apps[0].HdrSupported); Eq(1093255277, apps[1].Id);
            Eq("rtsp://192.168.1.20:48010", GameStreamXml.ParseLaunch("<root status_code=\"200\"><sessionUrl0>rtsp://192.168.1.20:48010</sessionUrl0><gamesession>1</gamesession></root>", "x").Url);
            Eq("rtsp://10.0.0.2:48010", GameStreamXml.ParseLaunch("<root status_code=\"200\"><gamesession>1</gamesession></root>", "10.0.0.2").Url);
            True(new PcSessionUrl("rtspenc://h:48010").Encrypted, "encrypted RTSP noticed");
            try { GameStreamXml.ParseAppList("<root status_code=\"401\" status_message=\"The client is not authorized.\"/>"); throw new Exception("no throw"); }
            catch (GameStreamException e) { Eq(401, e.Status); True(e.Message.Contains("not authorized"), e.Message); }
            try { GameStreamXml.ParseServerInfo("not xml"); throw new Exception("no throw"); } catch (GameStreamException) { }
            var round = GameStreamXml.ParseAppList(GameStreamXml.AppList([new PcApp(5, "A & B <x>")]));
            Eq("A & B <x>", round[0].Title);
        }),
        ("PC: control messages seal and open per direction; input packets have the GameStream layout", () =>
        {
            using var aes = new AesGcm(RandomNumberGenerator.GetBytes(16), 16);
            var plain = PcControl.Plain(PcControl.InputData, PcInput.Key(0x41, true, PcInput.ModShift));
            var sealedMsg = PcControl.Seal(aes, 7, fromClient: true, plain);
            Eq((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(sealedMsg));
            Eq(sealedMsg.Length - 4, (int)BinaryPrimitives.ReadUInt16LittleEndian(sealedMsg.AsSpan(2)));
            Eq(7u, BinaryPrimitives.ReadUInt32LittleEndian(sealedMsg.AsSpan(4)));
            True(PcControl.Open(aes, sealedMsg, fromClient: true)!.AsSpan().SequenceEqual(plain), "opens");
            True(PcControl.Open(aes, sealedMsg, fromClient: false) is null, "other direction's nonce fails");
            sealedMsg[^1] ^= 1;
            True(PcControl.Open(aes, sealedMsg, fromClient: true) is null, "tampering fails");
            var key = PcInput.Key(0x41, true, PcInput.ModShift);
            Eq("0000000A03000000004180010000", Convert.ToHexString(key));
            var pad = PcInput.Controller(new GamepadState(0, GamepadButtons.A | GamepadButtons.DPadUp | GamepadButtons.Nexus, 1f, -1f, 0, 0.5f, 1f, 0), 1);
            Eq(34, pad.Length);
            Eq(30u, BinaryPrimitives.ReadUInt32BigEndian(pad));
            Eq(0x0Cu, BinaryPrimitives.ReadUInt32LittleEndian(pad.AsSpan(4)));
            var c = PcInput.ParseController(PcInput.Parse(pad)!.Value.Body)!.Value;
            Eq(PcInput.A | PcInput.Up | PcInput.Home, c.Buttons);
            Eq((byte)255, c.LT); Eq((byte)0, c.RT); Eq((short)32767, c.LX); Eq((short)-32767, c.LY); Eq((short)16384, c.RY);
            Eq("0000000807000000FFFB0010", Convert.ToHexString(PcInput.MouseMove(-5, 16)));
            Eq("0000000A0A00000000780078", Convert.ToHexString(PcInput.Wheel(120))[..24]);
            var r = PcControl.ParseRumble(PcControl.RumblePayload(1, 0xFFFF, 0x1234))!.Value;
            Eq((1, (ushort)0xFFFF, (ushort)0x1234), r);
            True(PcControl.TerminationReason([0x80, 0x03, 0x00, 0x23]).Contains("closed"), "graceful quit reads as closed");
        }),
        ("PC: ENet delivers reliable messages in order over a lossy link", () =>
        {
            EnetConnection? a = null, b = null;
            int n = 0;
            var drop = new Random(3);
            var queueAB = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
            var queueBA = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
            a = new EnetConnection(p => { if (drop.Next(4) != 0) queueAB.Enqueue(p); });
            b = new EnetConnection(p => { if (drop.Next(4) != 0) queueBA.Enqueue(p); });
            var got = new List<string>();
            b.Received += (ch, d) => got.Add($"{ch}:{System.Text.Encoding.ASCII.GetString(d)}");
            bool up = false;
            a.Established += () => up = true;
            a.SendConnect(0xCAFE, 4);
            var t0 = DateTime.UtcNow;
            while (!up && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(5)) { Pump(); Thread.Sleep(5); }
            True(up, "connected through loss");
            Eq(0xCAFEu, b.ConnectData);
            for (int i = 0; i < 50; i++) a.SendReliable((byte)(i % 2), System.Text.Encoding.ASCII.GetBytes($"m{i}"));
            t0 = DateTime.UtcNow;
            while (got.Count < 50 && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(10)) { Pump(); Thread.Sleep(5); }
            Eq(50, got.Count);
            for (int ch = 0; ch < 2; ch++)
            {
                var order = got.Where(g => g.StartsWith($"{ch}:")).Select(g => int.Parse(g[3..])).ToList();
                True(order.SequenceEqual(order.OrderBy(x => x)), $"channel {ch} in order");
            }
            True(a.Resent > 0, "lost packets were resent");
            void Pump()
            {
                while (queueAB.TryDequeue(out var p)) b!.Process(p);
                while (queueBA.TryDequeue(out var p)) a!.Process(p);
                if (++n % 4 == 0) { a!.Service(); b!.Service(); }
            }
        }),
        ("PC: mDNS answers for _nvstream._tcp give name, address and port; RTSP messages parse", () =>
        {
            var ans = PcDiscovery.Answer("GAMING-PC", "gaming-pc.local", IPAddress.Parse("192.168.1.20"), 47989);
            var found = PcDiscovery.Parse(ans);
            Eq(1, found.Count);
            Eq(new DiscoveredPc("GAMING-PC", "192.168.1.20", 47989), found[0]);
            var q = PcDiscovery.Query();
            Eq(1, (int)BinaryPrimitives.ReadUInt16BigEndian(q.AsSpan(4)));
            Eq(0, PcDiscovery.Parse(new byte[5]).Count);
            var text = "RTSP/1.0 200 OK\r\nCSeq: 3\r\nSession: DEADBEEFCAFE;timeout = 90\r\nTransport: server_port=48000\r\nX-SS-Ping-Payload: ABCDEFGH12345678\r\nContent-Length: 4\r\n\r\nbody";
            var m = RtspMessage.ReadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), default).GetAwaiter().GetResult()!;
            Eq(200, m.Status); Eq("3", m["cseq"]); Eq("body", m.Body); Eq("ABCDEFGH12345678", m["X-SS-Ping-Payload"]);
            var sdp = PcRtspClient.Announce("192.168.1.5", new PcLaunchOptions { Width = 1280, Height = 720, Fps = 60, BitrateKbps = 15000 }, 1392, 5);
            Eq("1280", PcRtspClient.AnnounceValue(sdp, "x-nv-video[0].clientViewportWd"));
            Eq("5", PcRtspClient.AnnounceValue(sdp, "x-ss-general.encryptionEnabled"));
            var d = new PcDescribe("a=x-ss-general.encryptionSupported:5\r\na=x-ss-general.encryptionRequested:1\r\n");
            Eq(5u, d.EncryptionSupported); Eq(1u, d.EncryptionRequested); True(d.IsSunshine, "Sunshine");
            Eq(20, PcStreamClient.Ping("ABCDEFGH12345678", 1).Length);
            Eq("PING", System.Text.Encoding.ASCII.GetString(PcStreamClient.Ping(null, 1)));
        }),
        ("PC: saved PCs merge by id and address", () =>
        {
            var store = new PcHostStore(TempRoot());
            store.Upsert(new PcHost { Id = "ip:10.0.0.5", Address = "10.0.0.5", Name = "" });
            var h = store.Upsert(new PcHost { Id = "GUID-1", Address = "10.0.0.5", Name = "Den PC" });
            Eq(1, store.Load().Count);
            Eq("GUID-1", h.Id);
            store.Upsert(h with { ServerCertPem = "PEM" });
            var moved = store.Upsert(new PcHost { Id = "GUID-1", Address = "10.0.0.9", Name = "Den PC" });
            Eq("PEM", moved.ServerCertPem); // pin kept across an address change
            Eq("10.0.0.9", store.Find("Den PC")!.Address);
            store.Upsert(new PcHost { Id = "GUID-2", Address = "10.0.0.9", Name = "New PC" }); // another PC took the address
            Eq(1, store.Load().Count);
            Eq(null, store.Find("10.0.0.9")!.ServerCertPem);
            store.Upsert(moved);
            store.Remove("GUID-1");
            Eq(0, store.Load().Count);
        }),
        ("PC: loopback session with the fake host: pair by PIN, apps, launch, video with FEC, audio, input, rumble, quit", () =>
        {
            using var host = new PcFakeHost(new PcFakeHostOptions { Frames = 30 });
            var id = PcIdentity.LoadOrCreate(TempRoot());
            using var api = new GameStreamClient(id, "127.0.0.1", host.HttpPort, host.HttpsPort);
            var info = api.ServerInfoAsync().GetAwaiter().GetResult();
            Eq("Fake PC", info.HostName); Eq(false, info.Paired);

            // Wrong PIN first: caught, nothing paired.
            var wrong = Task.Run(() => api.PairAsync("1111", "Vexel test", wait: TimeSpan.FromSeconds(10)));
            Thread.Sleep(200);
            host.EnterPin("2222");
            try { wrong.GetAwaiter().GetResult(); throw new Exception("paired with the wrong PIN"); }
            catch (GameStreamException e) { True(e.Message.Contains("Wrong PIN"), e.Message); }
            Eq(0, host.PairedClients);
            // Right PIN (the host's PIN is now 2222).
            var pem = api.PairAsync("2222", "Vexel test", wait: TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            True(pem.Contains("BEGIN CERTIFICATE"), "pinned the PC's certificate");
            Eq(1, host.PairedClients);
            Eq(true, api.ServerInfoAsync().GetAwaiter().GetResult().Paired);
            // A client with a different certificate is refused over HTTPS.
            using (var stranger = new GameStreamClient(PcIdentity.LoadOrCreate(TempRoot()), "127.0.0.1", host.HttpPort, host.HttpsPort, pem))
                try { stranger.AppListAsync().GetAwaiter().GetResult(); throw new Exception("stranger got the app list"); }
                catch (GameStreamException e) { Eq(401, e.Status); }

            var apps = api.AppListAsync().GetAwaiter().GetResult();
            Eq(3, apps.Count);
            True(api.AppAssetAsync(apps[2].Id).GetAwaiter().GetResult() is { Length: > 8 } png && png[1] == (byte)'P', "box art PNG");

            using var stream = new PcStreamClient();
            var frames = new List<PcFrame>();
            int audio = 0;
            var rumble = new TaskCompletionSource<(int, float, float)>();
            var ended = new TaskCompletionSource<string>();
            stream.Frame += (f, _) => { lock (frames) frames.Add(f); };
            stream.Audio += (_, _) => Interlocked.Increment(ref audio);
            stream.Rumble += (p, l, h) => rumble.TrySetResult((p, l, h));
            stream.Ended += why => ended.TrySetResult(why);
            var opts = new PcLaunchOptions { Width = 1280, Height = 720, Fps = 60, BitrateKbps = 10_000 };
            stream.StartAsync(api, apps[2].Id, opts, packetSize: 1024).GetAwaiter().GetResult();
            Eq("1280x720x60", host.LastLaunchMode);
            True(host.ControlEncrypted && host.AudioEncrypted, "control and audio encrypted as offered");
            var t0 = DateTime.UtcNow;
            while ((frames.Count < 20 || audio < 40) && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
            True(frames.Count >= 20, $"frames: {frames.Count}");
            True(frames[0].Keyframe, "starts with a keyframe");
            True(PcVideoAssembler.HasIdr(frames[0].Data), "an IDR in the first frame");
            Eq(1, host.VideoPacketsDropped);
            // What arrived is real H.264 the decoder takes (when FFmpeg is installed).
            try
            {
                using var dec = new XStream.Core.Video.H264Decoder(preferHardware: false);
                int pictures = 0;
                PcFrame[] got;
                lock (frames) got = frames.Take(20).ToArray();
                foreach (var f in got)
                    using (var pic = dec.Decode(new XStream.Core.Rtp.AccessUnit(f.Data, f.RtpTimestamp, f.Keyframe, 0)))
                        if (pic is not null) { pictures++; Eq(320, pic.Width); Eq(192, pic.Height); }
                True(pictures >= 19, $"decoded {pictures} of 20");
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or TypeInitializationException)
            { Console.WriteLine("        decode skipped: FFmpeg not found"); }
            var st = stream.TakeStats();
            True(st.Recovered >= 1, "the dropped video packet came back from FEC");
            Eq(0L, st.FramesLost);
            True(audio >= 40, $"audio packets: {audio}");
            True(st.AudioRecovered >= 1, "the dropped audio packet came back from FEC");

            stream.SendGamepad(new GamepadState(0, GamepadButtons.A, 0, 0, 0, 0, 0, 0));
            stream.SendKey(0x57, true); stream.SendKey(0x57, false);
            stream.SendMouseMove(10, -4);
            stream.SendMouseButton(PcInput.ButtonLeft, true);
            stream.SendWheel(-120);
            True(rumble.Task.Wait(TimeSpan.FromSeconds(5)), "rumble came back");
            Eq(0, rumble.Task.Result.Item1);
            True(Math.Abs(rumble.Task.Result.Item2 - 0.5f) < 0.01f, "low motor about half");
            t0 = DateTime.UtcNow;
            while (host.Inputs.Count < 6 && DateTime.UtcNow - t0 < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
            var inputs = host.Inputs.ToArray();
            foreach (var want in new[] { "arrival 0", "pad 0 buttons 0x1000", "key 0x57 down", "key 0x57 up", "mouse 10,-4", "button 1 down", "wheel -120" })
                True(inputs.Contains(want), $"host saw '{want}' (got {string.Join(", ", inputs)})");
            True(!inputs.Contains("undecryptable"), "every control message decrypted");

            // Quit the app from the client: the host says so on the control stream.
            api.CancelAsync().GetAwaiter().GetResult();
            True(ended.Task.Wait(TimeSpan.FromSeconds(5)), "stream ended");
            True(ended.Task.Result.Contains("closed"), ended.Task.Result);
            Eq(0, host.CurrentGame);
        }),
    ];
}
