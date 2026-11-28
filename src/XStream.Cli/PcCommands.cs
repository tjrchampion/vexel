using System.Net;
using XStream.Core.Config;
using XStream.Core.Pc;
using XStream.Player;

/// <summary>
/// Gaming PCs (Sunshine / GameStream), from the command line:
///   xstream pc list                       saved PCs and PCs found on the network, with what they say about themselves
///   xstream pc add &lt;host[:port]&gt;          save a PC by address (port: its HTTP port, default 47989)
///   xstream pc pair &lt;host[:port]&gt; [--pin 1234]   pair: prints the PIN to type in Sunshine's web page, waits for it
///   xstream pc apps &lt;host&gt;                the apps on a paired PC
///   xstream pc stream &lt;host&gt; &lt;app id|name&gt; [--windowed] [--headless] [--software] [--seconds N] [--quit-other] [--menu]
///   xstream pc quit &lt;host&gt;                quit the app running on the PC
///   xstream pc fake-host [--pin 1234] [--bind 0.0.0.0] [--any-port] [--name "Fake PC"]
///                                         a pretend PC (test pattern, tone) to try all of the above without one
/// &lt;host&gt; is an address, or the name or id of a saved PC.
/// </summary>
static class PcCommands
{
    public static async Task<int> Run(string[] args)
    {
        string sub = args.Length > 1 ? args[1] : "help";
        string? Opt(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        bool Flag(string name) => args.Contains(name);
        var store = new PcHostStore();
        try
        {
            switch (sub)
            {
                case "list":
                {
                    var saved = store.Load();
                    var id = PcIdentity.LoadOrCreate();
                    Console.WriteLine($"This device: uniqueid {id.UniqueId} (certificate in {PcIdentity.Folder()})");
                    Console.WriteLine("Looking for PCs on the network…");
                    var found = await PcDiscovery.BrowseAsync(TimeSpan.FromSeconds(3));
                    var all = saved.Concat(found.Where(f => saved.All(s => s.Address != f.Address))
                        .Select(f => new PcHost { Id = "ip:" + f.Address, Address = f.Address, Name = f.Name, HttpPort = f.Port })).ToList();
                    if (all.Count == 0) { Console.WriteLine("No PCs saved or found. Add one: xstream pc add <address>"); break; }
                    foreach (var h in all)
                    {
                        using var api = new GameStreamClient(id, h.Address, h.HttpPort, h.HttpsPort, h.ServerCertPem);
                        string state;
                        try
                        {
                            var info = await api.ServerInfoAsync();
                            state = $"{info.HostName}, protocol {info.AppVersion}, {(info.Paired ? "paired" : h.Paired ? "paired here, but the PC doesn't know us" : "not paired")}" +
                                    (info.CurrentGame != 0 ? $", running app {info.CurrentGame}" : "");
                        }
                        catch (Exception ex) { state = "not answering (" + ex.Message + ")"; }
                        Console.WriteLine($"  {h.Address,-16} {(saved.Contains(h) ? "saved" : "found"),-6} {state}");
                    }
                    break;
                }
                case "add" or "pair":
                {
                    var h = await Probe(store, Need(args, 2, "address"));
                    Console.WriteLine($"{h.Name} at {h.Address} (id {h.Id})");
                    if (sub == "add") { Console.WriteLine("Saved. Pair with: xstream pc pair " + h.Address); break; }
                    string pin = Opt("--pin") ?? PcPairing.NewPin();
                    using var api = new GameStreamClient(PcIdentity.LoadOrCreate(), h.Address, h.HttpPort, h.HttpsPort);
                    Console.WriteLine($"\n  PIN: {pin}\n\n  On the PC, open Sunshine's web page (https://localhost:47990), go to PIN, and type it.\n");
                    var pem = await api.PairAsync(pin, "Vexel CLI on " + Environment.MachineName, m => Console.WriteLine("  " + m));
                    store.Upsert(h with { ServerCertPem = pem });
                    Console.WriteLine($"Paired with {h.Name}.");
                    break;
                }
                case "apps":
                {
                    var h = Saved(store, Need(args, 2, "PC"));
                    using var api = new GameStreamClient(PcIdentity.LoadOrCreate(), h.Address, h.HttpPort, h.HttpsPort, h.ServerCertPem);
                    var info = await api.ServerInfoAsync();
                    foreach (var a in await api.AppListAsync())
                        Console.WriteLine($"  {a.Id,12}  {a.Title}{(a.Id == info.CurrentGame ? "   (running)" : "")}{(a.HdrSupported ? "   HDR" : "")}");
                    break;
                }
                case "quit":
                {
                    var h = Saved(store, Need(args, 2, "PC"));
                    using var api = new GameStreamClient(PcIdentity.LoadOrCreate(), h.Address, h.HttpPort, h.HttpsPort, h.ServerCertPem);
                    await api.CancelAsync();
                    Console.WriteLine("Quit the app on " + h.Name);
                    break;
                }
                case "stream":
                {
                    var h = Saved(store, Need(args, 2, "PC"));
                    string want = Need(args, 3, "app id or name");
                    using var api = new GameStreamClient(PcIdentity.LoadOrCreate(), h.Address, h.HttpPort, h.HttpsPort, h.ServerCertPem);
                    // Synchronously: the video window has to be made on the main thread (macOS), so no await before it.
                    var apps = api.AppListAsync().GetAwaiter().GetResult();
                    var app = apps.FirstOrDefault(a => a.Id.ToString() == want) ?? apps.FirstOrDefault(a => a.Title.Equals(want, StringComparison.OrdinalIgnoreCase))
                              ?? apps.FirstOrDefault(a => a.Title.Contains(want, StringComparison.OrdinalIgnoreCase));
                    if (app is null) { Console.Error.WriteLine($"No app '{want}' on {h.Name}. Try: xstream pc apps {h.Address}"); return 1; }
                    var settings = AppSettings.Load();
                    var session = new PcSession();
                    session.StageChanged += (s, m) => Console.WriteLine($"[{s}] {m}");
                    session.Log += m => Console.WriteLine("  " + m);
                    session.ClientStats += s => Console.WriteLine(
                        $"  {s.Kbps / 1000,5:F1} Mbps  video {s.VideoPackets} packets, {s.Recovered} rebuilt by FEC, {s.FramesOut} frames, {s.FramesLost} lost  audio {s.AudioPackets} ({s.AudioRecovered} rebuilt)  ping {s.ControlRttMs:F0} ms");
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; session.Stop(); };
                    double secs = double.TryParse(Opt("--seconds"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s0) ? s0 : 0;
                    int code = session.Run(new PcOptions
                    {
                        Host = h, AppId = app.Id, AppName = app.Title, Settings = settings, Fullscreen = !Flag("--windowed") && settings.Fullscreen,
                        Headless = Flag("--headless"), HardwareDecode = !Flag("--software") && settings.HardwareDecode, StartHidden = false,
                        QuitOther = Flag("--quit-other"), Seconds = secs, OpenMenuAfterSeconds = Flag("--menu") ? 2 : 0,
                    });
                    Console.WriteLine($"{session.Frames} frames received");
                    return code;
                }
                case "fake-host":
                {
                    bool any = Flag("--any-port");
                    var bind = IPAddress.Parse(Opt("--bind") ?? "127.0.0.1");
                    using var host = new PcFakeHost(new PcFakeHostOptions
                    {
                        Name = Opt("--name") ?? "Fake PC", Bind = bind, Pin = Opt("--pin"),
                        HttpPort = any ? 0 : GameStreamPorts.Http, HttpsPort = any ? 0 : GameStreamPorts.Https, RtspPort = any ? 0 : GameStreamPorts.Rtsp,
                        VideoPort = any ? 0 : GameStreamPorts.Video, AudioPort = any ? 0 : GameStreamPorts.Audio, ControlPort = any ? 0 : GameStreamPorts.Control,
                    });
                    host.Log += m => Console.WriteLine("  " + m);
                    Console.WriteLine($"Fake PC on {bind}: HTTP {host.HttpPort}, HTTPS {host.HttpsPort}, RTSP {host.RtspPort}, video {host.VideoPort}, audio {host.AudioPort}, control {host.ControlPort}");
                    Console.WriteLine($"Try: xstream pc pair {bind}{(host.HttpPort != GameStreamPorts.Http ? ":" + host.HttpPort : "")}   then   xstream pc stream {bind} Desktop");
                    if (Opt("--pin") is null) Console.WriteLine("When pairing, type the PIN the client shows here and press Enter.");
                    using var stop = new CancellationTokenSource();
                    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
                    _ = Task.Run(() =>
                    {
                        string? line;
                        while ((line = Console.ReadLine()) is not null)
                            if (line.Trim().Length == 4 && line.Trim().All(char.IsDigit)) { host.EnterPin(line.Trim()); Console.WriteLine("  PIN entered"); }
                    });
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(500);
                        while (host.Inputs.TryDequeue(out var i)) Console.WriteLine("  input: " + i);
                    }
                    break;
                }
                default:
                    Console.WriteLine("xstream pc list | add <host> | pair <host> [--pin 1234] | apps <host> | stream <host> <app> [--windowed|--headless|--seconds N|--quit-other] | quit <host> | fake-host [--pin 1234] [--bind ip] [--any-port]");
                    break;
            }
        }
        catch (Exception ex) when (ex is GameStreamException or HttpRequestException or TimeoutException or ArgumentException)
        {
            Console.Error.WriteLine("PC: " + PcSession.Friendly(ex, "The PC"));
            return 1;
        }
        return 0;
    }

    private static string Need(string[] args, int i, string what) =>
        args.Length > i ? args[i] : throw new ArgumentException($"Missing {what}. See: xstream pc help");

    /// <summary>A saved PC by address, name or id (an unsaved address is probed and saved first).</summary>
    private static PcHost Saved(PcHostStore store, string key) =>
        store.Find(key) ?? store.Find(key.Split(':')[0]) ?? Probe(store, key).GetAwaiter().GetResult();

    /// <summary>Ask the PC at host[:port] who it is and save it.</summary>
    private static async Task<PcHost> Probe(PcHostStore store, string target)
    {
        string addr = target; int port = GameStreamPorts.Http;
        if (target.Count(c => c == ':') == 1 && int.TryParse(target[(target.IndexOf(':') + 1)..], out var p)) { addr = target[..target.IndexOf(':')]; port = p; }
        var known = store.Find(addr);
        using var api = new GameStreamClient(PcIdentity.LoadOrCreate(), addr, port, known?.HttpsPort ?? GameStreamPorts.Https, known?.ServerCertPem);
        var info = await api.ServerInfoAsync();
        return store.Upsert(new PcHost
        {
            Id = info.UniqueId.Length > 0 ? info.UniqueId : "ip:" + addr, Name = info.HostName, Address = addr, HttpPort = port,
            HttpsPort = info.HttpsPort, Mac = info.Mac,
        });
    }
}
