using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace XStream.Core.Pc;

/// <summary>What to ask the PC for when starting a stream.</summary>
public sealed record PcLaunchOptions
{
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public int Fps { get; init; } = 60;
    public int BitrateKbps { get; init; } = 20_000;
    /// <summary>Ask for HDR: HEVC Main10, BT.2020, PQ (the PC sends it when its display is in HDR mode).</summary>
    public bool Hdr { get; init; }
    /// <summary>The session key (AES-128) for the control stream and audio: random per launch, sent as "rikey".</summary>
    public byte[] RiKey { get; init; } = RandomNumberGenerator.GetBytes(16);
    /// <summary>The key id ("rikeyid"): audio packet IVs count up from it.</summary>
    public int RiKeyId { get; init; } = RandomNumberGenerator.GetInt32(int.MaxValue);
    /// <summary>Play the PC's sound on the PC too.</summary>
    public bool PlayAudioOnPc { get; init; }
    /// <summary>Let the host change its display mode to the stream's (GameStream "sops").</summary>
    public bool OptimizeSettings { get; init; }
    public int Controllers { get; init; } = 1;
}

/// <summary>
/// The GameStream HTTP API of one PC: serverinfo and pairing over plain HTTP (port 47989), and everything else over
/// HTTPS (47984) with this device's certificate, talking only to the PC whose certificate was pinned at pairing.
/// Requests are GETs with query parameters; answers are small XML documents (see <see cref="GameStreamXml"/>).
/// </summary>
public sealed class GameStreamClient : IDisposable
{
    private readonly PcIdentity _id;
    private readonly HttpClient _http;
    private HttpClient? _https;
    private X509Certificate2? _pinned;

    public string Address { get; }
    public int HttpPort { get; }
    public int HttpsPort { get; private set; }

    public GameStreamClient(PcIdentity id, string address, int httpPort = GameStreamPorts.Http, int httpsPort = GameStreamPorts.Https, string? pinnedCertPem = null)
    {
        _id = id;
        Address = address;
        HttpPort = httpPort;
        HttpsPort = httpsPort;
        _http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = Timeout.InfiniteTimeSpan };
        if (pinnedCertPem is not null) Pin(pinnedCertPem);
    }

    /// <summary>Trust this PC certificate (PEM) for HTTPS from now on.</summary>
    public void Pin(string certPem)
    {
        _pinned = X509Certificate2.CreateFromPem(certPem);
        _https?.Dispose();
        var tls = _id.TlsCertificate();
        var pinned = _pinned;
        _https = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { tls },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => tls,
                // The PC's certificate is self-signed: trust it only if it's exactly the one learnt while pairing.
                RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(pinned.RawData),
            },
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public bool HasPin => _pinned is not null;

    private string Host => Address.Contains(':') && !Address.StartsWith('[') ? $"[{Address}]" : Address;

    private string Query(string path, IEnumerable<(string, string)> args)
    {
        var all = new List<(string, string)> { ("uniqueid", _id.UniqueId), ("uuid", Guid.NewGuid().ToString("N")) };
        all.AddRange(args);
        return path + "?" + string.Join("&", all.Select(a => a.Item1 + "=" + Uri.EscapeDataString(a.Item2)));
    }

    private async Task<string> GetAsync(bool secure, string path, IEnumerable<(string, string)> args, TimeSpan timeout, CancellationToken ct)
    {
        var client = secure ? _https ?? throw new GameStreamException(401, "This PC isn't paired yet") : _http;
        string url = $"{(secure ? "https" : "http")}://{Host}:{(secure ? HttpsPort : HttpPort)}/{Query(path, args)}";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var resp = await client.GetAsync(url, cts.Token);
            return await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException($"The PC at {Address} didn't answer in time"); }
    }

    private async Task<byte[]> GetBytesAsync(string path, IEnumerable<(string, string)> args, CancellationToken ct)
    {
        var client = _https ?? throw new GameStreamException(401, "This PC isn't paired yet");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await client.GetAsync($"https://{Host}:{HttpsPort}/{Query(path, args)}", cts.Token);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(cts.Token);
    }

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(8);

    /// <summary>
    /// serverinfo: over HTTPS when paired (then PairStatus is meaningful), else HTTP. An HTTPS failure that looks like
    /// "not paired any more" (the PC forgot us, or a different PC answers at the address) falls back to HTTP and says
    /// Paired = false.
    /// </summary>
    public async Task<PcServerInfo> ServerInfoAsync(CancellationToken ct = default)
    {
        if (_https is not null)
            try
            {
                var info = GameStreamXml.ParseServerInfo(await GetAsync(true, "serverinfo", [], Short, ct));
                if (info.HttpsPort > 0) HttpsPort = info.HttpsPort;
                return info;
            }
            catch (Exception ex) when (ex is HttpRequestException or GameStreamException or IOException) { /* not paired any more: ask plainly */ }
        var plain = GameStreamXml.ParseServerInfo(await GetAsync(false, "serverinfo", [], Short, ct));
        if (plain.HttpsPort > 0) HttpsPort = plain.HttpsPort;
        return plain with { Paired = false };
    }

    /// <summary>
    /// Pair with the PIN the user types into the PC's web UI (Sunshine: PIN page). Blocks at the first step until they
    /// do (up to <paramref name="wait"/>). Returns the PC's certificate (PEM), also pinned here. Throws with a
    /// readable message on a wrong PIN or refusal.
    /// </summary>
    public async Task<string> PairAsync(string pin, string deviceName, Action<string>? progress = null, TimeSpan? wait = null, CancellationToken ct = default)
    {
        var info = await ServerInfoAsync(ct);
        bool sha256 = info.MajorVersion == 0 || info.MajorVersion >= 7;
        var salt = RandomNumberGenerator.GetBytes(PcPairing.SaltSize);
        var key = PcPairing.DeriveKey(salt, pin, sha256);
        (string, string)[] Base(params (string, string)[] more) => [("devicename", deviceName), ("updateState", "1"), .. more];
        async Task<(bool, string?)> Step(string? field, TimeSpan timeout, params (string, string)[] args) =>
            GameStreamXml.ParsePair(await GetAsync(false, "pair", Base(args), timeout, ct), field);
        try
        {
            progress?.Invoke($"Type {pin} on the PC");
            var (ok1, certHex) = await Step("plaincert", wait ?? TimeSpan.FromMinutes(3),
                ("phrase", "getservercert"), ("salt", PcPairing.Hex(salt)), ("clientcert", PcPairing.Hex(System.Text.Encoding.UTF8.GetBytes(_id.CertificatePem))));
            if (!ok1 || string.IsNullOrEmpty(certHex))
                throw new GameStreamException(0, "The PC turned pairing down. Is another device pairing with it right now?");
            var serverCert = PcPairing.CertFromHexPem(certHex);
            string serverPem = serverCert.ExportCertificatePem();

            progress?.Invoke("Checking the PIN");
            var challenge = RandomNumberGenerator.GetBytes(PcPairing.ChallengeSize);
            var (ok2, respHex) = await Step("challengeresponse", Short, ("clientchallenge", PcPairing.Hex(PcPairing.Encrypt(key, challenge))));
            if (!ok2 || respHex is null) throw new GameStreamException(0, "The PC stopped pairing");
            var resp = PcPairing.Decrypt(key, PcPairing.Unhex(respHex));
            int hl = PcPairing.HashSize(sha256);
            if (resp.Length < hl + PcPairing.ChallengeSize) throw new GameStreamException(0, "The PC sent a short pairing answer");
            var serverHash = resp[..hl];
            var serverChallenge = resp[hl..(hl + PcPairing.ChallengeSize)];

            var clientSecret = RandomNumberGenerator.GetBytes(PcPairing.SecretSize);
            var clientHash = PcPairing.Hash(sha256, serverChallenge, PcIdentity.Signature(_id.Certificate), clientSecret);
            var (ok3, secretHex) = await Step("pairingsecret", Short, ("serverchallengeresp", PcPairing.Hex(PcPairing.Encrypt(key, clientHash))));
            if (!ok3 || secretHex is null) throw new GameStreamException(0, "The PC stopped pairing");
            var ps = PcPairing.Unhex(secretHex);
            if (ps.Length <= PcPairing.SecretSize) throw new GameStreamException(0, "The PC sent a short pairing answer");
            var serverSecret = ps[..PcPairing.SecretSize];
            bool signed = PcPairing.Verify(serverCert, serverSecret, ps[PcPairing.SecretSize..]);
            bool pinOk = CryptographicOperations.FixedTimeEquals(serverHash, PcPairing.Hash(sha256, challenge, PcIdentity.Signature(serverCert), serverSecret));
            if (!signed) throw new GameStreamException(0, "The PC's answer wasn't signed by its certificate. Pairing stopped for safety.");
            if (!pinOk) throw new GameStreamException(0, "Wrong PIN. Check the number and try again.");

            var (ok4, _) = await Step(null, Short, ("clientpairingsecret", PcPairing.Hex([.. clientSecret, .. PcPairing.Sign(_id.Key, clientSecret)])));
            if (!ok4) throw new GameStreamException(0, "The PC didn't accept the pairing (wrong PIN?)");

            progress?.Invoke("Confirming");
            Pin(serverPem);
            var (ok5, _) = GameStreamXml.ParsePair(await GetAsync(true, "pair", Base(("phrase", "pairchallenge")), Short, ct), null);
            if (!ok5) throw new GameStreamException(0, "The PC didn't confirm the pairing");
            return serverPem;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _ = UnpairQuietlyAsync();
            throw;
        }
    }

    private async Task UnpairQuietlyAsync()
    {
        try { await GetAsync(false, "unpair", [], Short, CancellationToken.None); } catch { }
    }

    public async Task UnpairAsync(CancellationToken ct = default) => await GetAsync(false, "unpair", [], Short, ct);

    public async Task<List<PcApp>> AppListAsync(CancellationToken ct = default) =>
        GameStreamXml.ParseAppList(await GetAsync(true, "applist", [], Short, ct));

    /// <summary>An app's box art (PNG), or null when the PC has none.</summary>
    public async Task<byte[]?> AppAssetAsync(int appId, CancellationToken ct = default)
    {
        try
        {
            var b = await GetBytesAsync("appasset", [("appid", appId.ToString(CultureInfo.InvariantCulture)), ("AssetType", "2"), ("AssetIdx", "0")], ct);
            return b.Length > 0 ? b : null;
        }
        catch (HttpRequestException) { return null; }
    }

    private static IEnumerable<(string, string)> StreamArgs(PcLaunchOptions o)
    {
        // surroundAudioInfo: channel mask << 16 | channels (stereo: front left + right).
        yield return ("mode", $"{o.Width}x{o.Height}x{o.Fps}");
        yield return ("additionalStates", "1");
        yield return ("sops", o.OptimizeSettings ? "1" : "0");
        yield return ("rikey", PcPairing.Hex(o.RiKey));
        yield return ("rikeyid", o.RiKeyId.ToString(CultureInfo.InvariantCulture));
        yield return ("localAudioPlayMode", o.PlayAudioOnPc ? "1" : "0");
        yield return ("surroundAudioInfo", ((0x3 << 16) | 2).ToString(CultureInfo.InvariantCulture));
        yield return ("remoteControllersBitmap", ((1 << Math.Clamp(o.Controllers, 1, 16)) - 1).ToString(CultureInfo.InvariantCulture));
        yield return ("gcmap", ((1 << Math.Clamp(o.Controllers, 1, 16)) - 1).ToString(CultureInfo.InvariantCulture));
        yield return ("gcpersist", "0");
        // This client understands the encrypted control stream (Sunshine's "core version").
        yield return ("corever", "1");
        if (o.Hdr) yield return ("hdrMode", "1");
    }

    /// <summary>Start an app (nothing running) or come back to it (it's the one running).</summary>
    public async Task<PcSessionUrl> LaunchAsync(int appId, PcLaunchOptions o, CancellationToken ct = default) =>
        GameStreamXml.ParseLaunch(await GetAsync(true, "launch", [("appid", appId.ToString(CultureInfo.InvariantCulture)), .. StreamArgs(o)], TimeSpan.FromSeconds(40), ct), Address);

    public async Task<PcSessionUrl> ResumeAsync(PcLaunchOptions o, CancellationToken ct = default) =>
        GameStreamXml.ParseLaunch(await GetAsync(true, "resume", StreamArgs(o), TimeSpan.FromSeconds(40), ct), Address);

    /// <summary>Quit the running app on the PC.</summary>
    public async Task CancelAsync(CancellationToken ct = default)
    {
        var r = GameStreamXml.Root(await GetAsync(true, "cancel", [], TimeSpan.FromSeconds(20), ct));
        if (GameStreamXml.Value(r, "cancel") == "0") throw new GameStreamException(0, "The PC couldn't quit the app");
    }

    public void Dispose()
    {
        _http.Dispose();
        _https?.Dispose();
    }
}
