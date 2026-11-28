using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace XStream.Core.Pc;

/// <summary>
/// The arithmetic of GameStream PIN pairing, shared by the client (<see cref="GameStreamClient.PairAsync"/>) and the
/// fake host in tests. Both sides know a 4-digit PIN (shown here, typed into the PC's web UI) and prove it to each
/// other without sending it, binding both certificates on the way:
///
///  1. getservercert: client sends a random salt and its certificate; the PC answers with its certificate once the
///     user has typed the PIN. Both derive key = first 16 bytes of SHA-256(salt || PIN) (SHA-1 for hosts older than
///     protocol 7). All encryption below is AES-128-ECB without padding under that key.
///  2. clientchallenge: client sends E(random 16-byte challenge); PC answers E(H(challenge || PC cert signature ||
///     PC secret) || PC challenge).
///  3. serverchallengeresp: client sends E(H(PC challenge || client cert signature || client secret)); PC answers
///     its secret plus an RSA-SHA256 signature of it. The client checks the signature against the PC's certificate
///     and the hash from step 2 (a mismatch means a wrong PIN, or someone in the middle).
///  4. clientpairingsecret: client sends its secret plus its signature; the PC does the same checks and says paired.
///  5. pairchallenge over HTTPS with the client certificate: confirms the PC now trusts it.
/// </summary>
public static class PcPairing
{
    public const int SaltSize = 16, ChallengeSize = 16, SecretSize = 16;

    /// <summary>A fresh random 4-digit PIN (leading zeros allowed).</summary>
    public static string NewPin() => RandomNumberGenerator.GetInt32(0, 10_000).ToString("D4");

    public static byte[] DeriveKey(ReadOnlySpan<byte> salt, string pin, bool sha256 = true)
    {
        var input = new byte[salt.Length + pin.Length];
        salt.CopyTo(input);
        System.Text.Encoding.UTF8.GetBytes(pin, input.AsSpan(salt.Length));
        var hash = sha256 ? SHA256.HashData(input) : SHA1.HashData(input);
        return hash[..16];
    }

    public static byte[] Hash(bool sha256, params byte[][] parts)
    {
        var all = parts.SelectMany(p => p).ToArray();
        return sha256 ? SHA256.HashData(all) : SHA1.HashData(all);
    }

    public static int HashSize(bool sha256) => sha256 ? 32 : 20;

    /// <summary>AES-128-ECB, no padding: data is zero-padded up to a whole block.</summary>
    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var padded = new byte[(data.Length + 15) / 16 * 16];
        data.CopyTo(padded);
        return aes.EncryptEcb(padded, PaddingMode.None);
    }

    public static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> data)
    {
        if (data.Length % 16 != 0) throw new CryptographicException("Not a whole number of AES blocks");
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptEcb(data, PaddingMode.None);
    }

    public static byte[] Sign(RSA key, byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    public static bool Verify(X509Certificate2 cert, byte[] data, byte[] signature)
    {
        using var rsa = cert.GetRSAPublicKey();
        return rsa is not null && rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <summary>Hex as the API sends it (either case is accepted).</summary>
    public static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b);
    public static byte[] Unhex(string? s) => string.IsNullOrEmpty(s) ? [] : Convert.FromHexString(s.Trim());

    public static X509Certificate2 CertFromHexPem(string hex) =>
        X509Certificate2.CreateFromPem(System.Text.Encoding.UTF8.GetString(Unhex(hex)));
}

/// <summary>
/// The PC's half of pairing, one client at a time: used by the fake host to check the client against the protocol
/// (and by tests that run both halves in memory). Each method takes a step's hex input and returns its hex answer.
/// </summary>
public sealed class PcPairingServer(X509Certificate2 serverCert, RSA serverKey, string pin, bool sha256 = true)
{
    private byte[] _key = [];
    private X509Certificate2? _client;
    private readonly byte[] _serverSecret = RandomNumberGenerator.GetBytes(PcPairing.SecretSize);
    private readonly byte[] _serverChallenge = RandomNumberGenerator.GetBytes(PcPairing.ChallengeSize);
    private byte[] _clientHash = [];

    public X509Certificate2? ClientCertificate => _client;
    public bool Paired { get; private set; }

    /// <summary>Step 1: remember the client and derive the key. Returns the PC certificate as hex PEM.</summary>
    public string GetServerCert(string saltHex, string clientCertHex)
    {
        _key = PcPairing.DeriveKey(PcPairing.Unhex(saltHex), pin, sha256);
        _client = PcPairing.CertFromHexPem(clientCertHex);
        return PcPairing.Hex(System.Text.Encoding.UTF8.GetBytes(serverCert.ExportCertificatePem()));
    }

    /// <summary>Step 2: E(H(client challenge || PC cert signature || PC secret) || PC challenge).</summary>
    public string ClientChallenge(string encryptedHex)
    {
        var challenge = PcPairing.Decrypt(_key, PcPairing.Unhex(encryptedHex))[..PcPairing.ChallengeSize];
        var hash = PcPairing.Hash(sha256, challenge, PcIdentity.Signature(serverCert), _serverSecret);
        return PcPairing.Hex(PcPairing.Encrypt(_key, [.. hash, .. _serverChallenge]));
    }

    /// <summary>Step 3: keep the client's hash; answer with the PC secret and its signature.</summary>
    public string ServerChallengeResponse(string encryptedHex)
    {
        _clientHash = PcPairing.Decrypt(_key, PcPairing.Unhex(encryptedHex))[..PcPairing.HashSize(sha256)];
        return PcPairing.Hex([.. _serverSecret, .. PcPairing.Sign(serverKey, _serverSecret)]);
    }

    /// <summary>Step 4: check the client's secret, signature and hash. True: paired.</summary>
    public bool ClientPairingSecret(string hex)
    {
        var b = PcPairing.Unhex(hex);
        if (_client is null || b.Length <= PcPairing.SecretSize) return false;
        var secret = b[..PcPairing.SecretSize];
        var sig = b[PcPairing.SecretSize..];
        var expect = PcPairing.Hash(sha256, _serverChallenge, PcIdentity.Signature(_client), secret);
        Paired = PcPairing.Verify(_client, secret, sig) && CryptographicOperations.FixedTimeEquals(expect, _clientHash);
        return Paired;
    }
}
