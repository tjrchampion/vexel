using System.Net;
using XStream.Core.Config;
using XStream.Core.PlayStation;
using XStream.Core.PlayStation.Testing;
using XStream.Player;

/// <summary>
/// PlayStation Remote Play from the command line (pairing, wake and streaming go through vexel-ps, the helper):
///   xstream ps discover [--address ip]          consoles on this network (or at that address), on or in rest mode
///   xstream ps register &lt;ip&gt; [--pin 12345678] [--account ID]   pair with the PIN the console shows (asks for what's missing)
///   xstream ps register &lt;ip&gt; --regist-key HEX --rp-key HEX         save a pairing made elsewhere (sends nothing)
///   xstream ps wake &lt;ip&gt;                        wake a paired console from rest mode
///   xstream ps stream &lt;ip&gt; [--headless] [--windowed] [--seconds N]   stream it (the real player)
///   xstream ps standby &lt;ip&gt;                     put it in rest mode
///   xstream ps helper                           where vexel-ps is, its version, and its self-test
///   xstream ps fake [--ps4] [--standby]         a pretend console's discovery on 127.0.0.1 until Ctrl+C (for the app)
///   xstream ps stream --fake [--headless] [--seconds N] [--loss N]   the whole flow against a pretend console
/// </summary>
static class PsHarness
{
    static string? Opt(string[] a, string name) { int i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    static double Num(string[] a, string name, double dflt) =>
        double.TryParse(Opt(a, name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : dflt;
    static IPAddress Ip(string[] a)
    {
        if (a.Length > 2 && IPAddress.TryParse(a[2], out var ip)) return ip;
        throw new PsException("Give the console's IP address (see: xstream ps discover).");
    }

    public static int Run(string[] args)
    {
        try { return RunAsync(args).GetAwaiter().GetResult(); }
        catch (PsException e) { Console.Error.WriteLine(e.Message); return 1; }
    }

    static async Task<int> RunAsync(string[] a)
    {
        string sub = a.Length > 1 ? a[1] : "";
        switch (sub)
        {
            case "discover":
            {
                IPAddress? target = Opt(a, "--address") is { } s ? IPAddress.Parse(s) : null;
                var found = await PsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(3), target);
                var store = PsStore.Load();
                foreach (var c in found)
                    Console.WriteLine($"{c.Address,-16} {c.KindName}  {c.Name,-24} {(c.Power == PsPower.On ? "on" : c.Power == PsPower.Standby ? "rest mode" : "?"),-10} " +
                                      $"{(store.Find(c.HostId) is null ? "not paired" : "paired")}  {c.RunningTitle}");
                if (found.Count == 0) Console.WriteLine("No PlayStation answered.");
                return 0;
            }
            case "register":
            {
                var ip = Ip(a);
                var store = PsStore.Load();
                var found = (await PsDiscovery.DiscoverAsync(TimeSpan.FromSeconds(2), ip)).FirstOrDefault()
                            ?? throw new PsException($"Nothing answered at {ip}.");
                if (Opt(a, "--regist-key") is { } rk && Opt(a, "--rp-key") is { } rpk)
                {
                    if (rk.Length != 32 || !rk.All(Uri.IsHexDigit)) throw new PsException("--regist-key is 32 hex digits (16 bytes, as vexel-ps gives it).");
                    if (rpk.Length != 32 || !rpk.All(Uri.IsHexDigit)) throw new PsException("--rp-key is 32 hex digits.");
                    store.With(new PsRegisteredConsole { HostId = found.HostId, Name = found.Name, Kind = found.Kind, Address = ip.ToString(), RegistKey = rk.ToLowerInvariant(), RpKey = rpk.ToLowerInvariant() }).Save();
                    Console.WriteLine($"Saved the pairing for {found.Name}.");
                    return 0;
                }
                var account = PsAccountId.Normalize(Opt(a, "--account") ?? store.AccountId ?? Ask("PSN account ID: "), out var aproblem) ?? throw new PsException(aproblem);
                var pin = PsRegistration.NormalizePin(Opt(a, "--pin") ?? Ask($"PIN shown on the {found.KindName}: "), out var pproblem) ?? throw new PsException(pproblem);
                var reg = await PsRegistration.RegisterAsync(found, account, pin, log: Console.WriteLine);
                (store with { AccountId = account }).With(reg).Save();
                Console.WriteLine($"Paired with {reg.Name}. Saved to {PsStore.DefaultPath}.");
                return 0;
            }
            case "wake":
            {
                var ip = Ip(a);
                var reg = PsStore.Load().Find(ip.ToString()) ?? throw new PsException($"{ip} isn't paired. Register it first.");
                await PsRemote.WakeAsync(ip, reg);
                Console.WriteLine("Wake sent. Waiting for it to come on…");
                Console.WriteLine(await PsDiscovery.WaitUntilOnAsync(ip, TimeSpan.FromSeconds(30)) is { } on ? $"{on.Name} is on." : "It didn't say it was on within 30 s.");
                return 0;
            }
            case "standby":
            {
                var ip = Ip(a);
                var store = PsStore.Load();
                var reg = store.Find(ip.ToString()) ?? throw new PsException($"{ip} isn't paired.");
                // Rest mode is asked for over a session, so open a small one first.
                using var s = new PsStream();
                s.Log += m => Console.WriteLine("  " + m);
                var ended = new TaskCompletionSource();
                s.Ended += (_, _) => ended.TrySetResult();
                await s.ConnectAsync(ip, reg, new PsStreamOptions { Width = 1280, Height = 720, Fps = 30, Kbps = 5000, AccountId = store.AccountId });
                s.Standby();
                await Task.WhenAny(ended.Task, Task.Delay(5000));
                Console.WriteLine("Rest mode asked for.");
                return 0;
            }
            case "helper":
                return await Helper();
            case "stream":
                return Stream(a);
            case "fake":
                return Fake(a);
            default:
                Console.WriteLine("xstream ps discover [--address ip] | register <ip> [--pin N] [--account ID] | wake <ip> | stream <ip> [--headless] [--seconds N] | standby <ip> | helper | fake | stream --fake");
                return sub.Length == 0 ? 0 : 1;
        }
    }

    static string Ask(string prompt) { Console.Write(prompt); return Console.ReadLine() ?? ""; }

    static async Task<int> Helper()
    {
        var path = PsHelperLocator.Find();
        if (path is null) { Console.WriteLine(PsHelperLocator.MissingMessage); Console.WriteLine("Build it with scripts/build-ps-helper.sh."); return 1; }
        Console.WriteLine($"vexel-ps: {path}");
        using var c = PsHelperClient.Start(fake: true);
        var ready = await c.WaitReadyAsync();
        Console.WriteLine($"  version {ready["version"]}, protocol {ready["protocol"]}, chiaki-ng {ready["chiaki"]}");
        Console.WriteLine($"  {ready["license"]}; source: {ready["source"]}");
        var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path, "--self-test") { UseShellExecute = false });
        p?.WaitForExit();
        return p?.ExitCode ?? 1;
    }

    static int Stream(string[] a)
    {
        bool fakeMode = a.Contains("--fake");
        PsRegisteredConsole reg;
        IPAddress ip;
        string? account = null;
        Func<PsHelperClient>? helper = null;
        if (fakeMode)
        {
            // The real helper pretending to be a console when it's built (vexel-ps --fake), else Vexel's own pretend helper.
            int loss = (int)Num(a, "--loss", 0);
            helper = PsHelperLocator.Find() is not null && loss == 0
                ? () => PsHelperClient.Start(fake: true)
                : () => PsFakeHelper.Connect(out _, dropEvery: loss > 0 ? Math.Max(2, 100 / loss) : 0);
            ip = IPAddress.Loopback;
            var found = new PsFoundConsole(ip, PsConsoleKind.PS5, PsPower.On, "FAKE0000PS5", "Fake PS5", 997, "", "", null, null);
            account = PsAccountId.FromNumber(42);
            reg = PsRegistration.RegisterAsync(found, account, PsFakeHelper.Pin, Console.WriteLine, helper).GetAwaiter().GetResult();
        }
        else
        {
            ip = Ip(a);
            var store = PsStore.Load();
            reg = store.Find(ip.ToString()) ?? throw new PsException($"{ip} isn't paired. Run: xstream ps register {ip}");
            account = store.AccountId;
        }
        var settings = AppSettings.Load();
        var session = new PlayStationSession();
        session.StageChanged += (s, m) => Console.WriteLine($"[{s}] {m}");
        session.Log += m => Console.WriteLine("  " + m);
        session.StreamStats += s => Console.WriteLine($"  {s.Frames} frames ({s.FramesRecovered} rebuilt, {s.FramesLost} lost), {s.AudioPackets} sound packets, {s.Kbps / 1000:F1} Mbps, {s.LossPct:F1}% loss");
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; session.Stop(); };
        if (Num(a, "--seconds", 0) is > 0 and var secs) _ = Task.Delay(TimeSpan.FromSeconds(secs)).ContinueWith(_ => session.Stop());
        return session.Run(new PlayStationOptions
        {
            Console = reg, Address = ip, AccountId = account, Settings = settings, Helper = helper, Wake = !fakeMode,
            Headless = a.Contains("--headless"), Fullscreen = !a.Contains("--windowed") && settings.Fullscreen && !fakeMode, StartHidden = false,
        });
    }

    static int Fake(string[] a)
    {
        bool ps4 = a.Contains("--ps4");
        using var fake = new PsFakeDiscovery
        {
            Kind = ps4 ? PsConsoleKind.PS4 : PsConsoleKind.PS5, Name = ps4 ? "Fake PS4" : "Fake PS5", HostId = ps4 ? "FAKE0000PS4" : "FAKE0000PS5",
            Power = a.Contains("--standby") ? PsPower.Standby : PsPower.On,
        };
        Console.WriteLine($"Pretend {fake.Name} answering discovery on 127.0.0.1 (pair with PIN {PsFakeHelper.Pin}). To use it from Vexel or the CLI, set:");
        Console.WriteLine($"  XSTREAM_PS_PORTS={fake.Ports.Discovery}");
        Console.WriteLine("  XSTREAM_PS_FAKE=1          (the helper pretends to be the console: nothing is sent on the network)");
        Console.WriteLine("Ctrl+C to stop.");
        var quit = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
        quit.Wait();
        return 0;
    }
}
