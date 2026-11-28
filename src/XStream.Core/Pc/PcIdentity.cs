using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XStream.Core.Config;
using XStream.Core.Security;

namespace XStream.Core.Pc;

/// <summary>
/// This device as a GameStream client: a self-signed RSA-2048 certificate and its key, made once. The certificate is
/// ~/.xstream/pc/client.pem; the private key is in the secret store (<see cref="SecretStore.PcClientKey"/>; older
/// versions kept it in pc/client.key, which is moved there once). Pairing teaches the PC this certificate; from then on
/// the PC knows us by it (every HTTPS request presents it), so losing either means pairing again.
/// </summary>
public sealed class PcIdentity
{
    public X509Certificate2 Certificate { get; }
    public RSA Key { get; }
    /// <summary>The certificate as PEM text (what pairing sends, hex-encoded).</summary>
    public string CertificatePem { get; }
    /// <summary>A 16-hex-digit id sent as "uniqueid" (older hosts tell clients apart by it; Sunshine uses the certificate).</summary>
    public string UniqueId { get; }

    private PcIdentity(string certPem, string keyPem, string uniqueId)
    {
        CertificatePem = certPem;
        Key = RSA.Create();
        Key.ImportFromPem(keyPem);
        Certificate = X509Certificate2.CreateFromPem(certPem);
        UniqueId = uniqueId;
    }

    public static string Folder(string? root = null) => CreateDir(Path.Combine(root ?? AppPaths.Root, "pc"));
    private static string CreateDir(string d) { Directory.CreateDirectory(d); return d; }

    /// <summary>
    /// The saved identity, made the first time it's needed. <paramref name="root"/>: tests use a folder of their own,
    /// whose key stays a file there unless they pass a <paramref name="secrets"/> store too.
    /// </summary>
    public static PcIdentity LoadOrCreate(string? root = null, ISecretStore? secrets = null)
    {
        secrets ??= root is null ? SecretStore.Default : null;
        var dir = Folder(root);
        string certPath = Path.Combine(dir, "client.pem"), keyPath = Path.Combine(dir, "client.key"), idPath = Path.Combine(dir, "uniqueid");
        string? keyPem = secrets?.Get(SecretStore.PcClientKey) ?? (File.Exists(keyPath) ? File.ReadAllText(keyPath) : null);
        if (File.Exists(certPath) && keyPem is not null)
            try
            {
                string id = File.Exists(idPath) ? File.ReadAllText(idPath).Trim() : NewUniqueId();
                if (!File.Exists(idPath)) File.WriteAllText(idPath, id);
                return new PcIdentity(File.ReadAllText(certPath), keyPem, id);
            }
            catch (CryptographicException) { /* damaged: make a new one (the PC needs pairing again) */ }
        var (cert, key) = Create("NVIDIA GameStream Client");
        string uid = NewUniqueId();
        if (secrets is not null)
        {
            secrets.Set(SecretStore.PcClientKey, key);
            if (File.Exists(keyPath)) File.Delete(keyPath);
        }
        else WritePrivate(keyPath, key);
        File.WriteAllText(certPath, cert);
        File.WriteAllText(idPath, uid);
        return new PcIdentity(cert, key, uid);
    }

    private static string NewUniqueId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    /// <summary>The key file is readable by this user only (macOS/Linux; Windows profiles are private already).</summary>
    private static void WritePrivate(string path, string text)
    {
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
    }

    /// <summary>A new self-signed certificate (SHA-256, RSA-2048, 20 years): (certificate PEM, PKCS#8 key PEM).</summary>
    public static (string CertPem, string KeyPem) Create(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        using var cert = req.CreateSelfSigned(now, now.AddYears(20));
        return (cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>
    /// The certificate with its key, in a form TLS can use on every platform (Windows and macOS refuse keys that
    /// only live in memory for TLS, so it goes through a PKCS#12 round trip).
    /// </summary>
    public X509Certificate2 TlsCertificate() => WithKey(Certificate, Key);

    public static X509Certificate2 WithKey(X509Certificate2 cert, RSA key)
    {
        using var joined = cert.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(joined.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.Exportable);
    }

    /// <summary>The signature bytes of a certificate (its signatureValue): pairing hashes these to bind both certificates.</summary>
    public static byte[] Signature(X509Certificate2 cert)
    {
        var outer = new AsnReader(cert.RawData, AsnEncodingRules.DER).ReadSequence();
        outer.ReadEncodedValue(); // tbsCertificate
        outer.ReadEncodedValue(); // signatureAlgorithm
        return outer.ReadBitString(out _);
    }
}
