using System.Security.Cryptography;
using System.Text;

namespace XStream.Core.Party;

/// <summary>Someone's public keys as the server passes them on. Only used once they match that person's friend code.</summary>
public sealed record PartyPeer(string Id, byte[] Key, byte[] Dh)
{
    /// <summary>The keys, if they really are this friend code's (the server can't swap in its own). Public for tests.</summary>
    public static PartyPeer? Verify(string id, byte[]? key, byte[]? dh, byte[]? dhSig)
    {
        if (key is not { Length: 65 } || dh is not { Length: 65 } || dhSig is null || PartyIdentity.IdOf(key) != id) return null;
        try
        {
            using var ec = ECDsa.Create(PartyIdentity.Public(key));
            if (!ec.VerifyData(PartyIdentity.Signed(PartyIdentity.DhPurpose, dh), dhSig, HashAlgorithmName.SHA256)) return null;
            using var check = ECDiffieHellman.Create(PartyIdentity.Public(dh)); // a point on the curve
            return new PartyPeer(id, key, dh);
        }
        catch (CryptographicException) { return null; }
    }
}

/// <summary>
/// Who you are to the party server: keys made on this device and kept in its secret store. No account, no password, no
/// email. Your friend code is a hash of the public key, so it can't be anyone else's. Messages are encrypted from device
/// to device (a fresh key each time plus both people's own, AES-GCM), so the server can't read or change them.
/// </summary>
public sealed class PartyIdentity : IDisposable
{
    public const string SecretKey = "party-identity";
    internal const string AuthPurpose = "vexel-party-auth:v1", DhPurpose = "vexel-party-dh:v1", MessagePurpose = "vexel-party-msg:v1";
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private readonly ECDsa _sign;
    private readonly ECDiffieHellman _dh;

    private PartyIdentity(ECDsa sign, ECDiffieHellman dh)
    {
        (_sign, _dh) = (sign, dh);
        Key = Raw(sign.ExportParameters(false));
        Dh = Raw(dh.ExportParameters(false));
        DhSig = sign.SignData(Signed(DhPurpose, Dh), HashAlgorithmName.SHA256);
        Id = IdOf(Key);
    }

    public string Id { get; }
    public byte[] Key { get; }
    public byte[] Dh { get; }
    public byte[] DhSig { get; }

    public static PartyIdentity New() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256), ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256));

    public string Export() => Convert.ToBase64String(_sign.ExportPkcs8PrivateKey()) + "." + Convert.ToBase64String(_dh.ExportPkcs8PrivateKey());

    public static PartyIdentity? Import(string? text)
    {
        if (text?.Split('.') is not [var a, var b]) return null;
        try
        {
            var s = ECDsa.Create();
            s.ImportPkcs8PrivateKey(Convert.FromBase64String(a), out _);
            var d = ECDiffieHellman.Create();
            d.ImportPkcs8PrivateKey(Convert.FromBase64String(b), out _);
            return new PartyIdentity(s, d);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    public byte[] SignAuth(string host, byte[] nonce) => _sign.SignData(Signed(AuthPurpose, [.. Encoding.UTF8.GetBytes(host + "|"), .. nonce]), HashAlgorithmName.SHA256);

    // ---- Friend codes ----

    public static string IdOf(byte[] key)
    {
        var h = SHA256.HashData(key);
        var sb = new StringBuilder(24);
        for (int i = 0; i < 15; i += 5)
        {
            ulong v = 0;
            for (int j = 0; j < 5; j++) v = v << 8 | h[i + j];
            for (int s = 35; s >= 0; s -= 5) sb.Append(Alphabet[(int)(v >> s & 31)]);
        }
        return sb.ToString();
    }

    /// <summary>"ABCDEF-GHJKMN-PQRSTV-WXYZ01".</summary>
    public static string Pretty(string id) => string.Join('-', id.Chunk(6).Select(c => new string(c)));

    /// <summary>A friend code however it was typed or pasted (case, dashes, spaces, O for 0, I or L for 1).</summary>
    public static string? ParseCode(string? text)
    {
        var t = new string((text ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()).Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return t.Length == 24 && t.All(c => Alphabet.Contains(c)) ? t : null;
    }

    // ---- Messages ----

    /// <summary>version, ephemeral public key (65), nonce (12), tag (16), ciphertext.</summary>
    public byte[] Seal(PartyPeer to, byte[] plain)
    {
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var ephPub = Raw(eph.ExportParameters(false));
        using var peer = ECDiffieHellman.Create(Public(to.Dh));
        var key = MessageKey(eph.DeriveRawSecretAgreement(peer.PublicKey), _dh.DeriveRawSecretAgreement(peer.PublicKey), ephPub, Id, to.Id);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var body = new byte[plain.Length];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, body, tag);
        return [1, .. ephPub, .. nonce, .. tag, .. body];
    }

    /// <summary>The message, or null if it isn't from them, isn't for us or was changed.</summary>
    public byte[]? Open(PartyPeer from, byte[]? data)
    {
        if (data is not { Length: >= 94 } || data[0] != 1) return null;
        try
        {
            var ephPub = data[1..66];
            using var eph = ECDiffieHellman.Create(Public(ephPub));
            using var peer = ECDiffieHellman.Create(Public(from.Dh));
            var key = MessageKey(_dh.DeriveRawSecretAgreement(eph.PublicKey), _dh.DeriveRawSecretAgreement(peer.PublicKey), ephPub, from.Id, Id);
            var plain = new byte[data.Length - 94];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(data.AsSpan(66, 12), data.AsSpan(94), data.AsSpan(78, 16), plain);
            return plain;
        }
        catch (CryptographicException) { return null; }
    }

    private static byte[] MessageKey(byte[] ephemeral, byte[] own, byte[] ephPub, string from, string to) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, [.. ephemeral, .. own], 32, salt: ephPub, info: Encoding.UTF8.GetBytes($"{MessagePurpose}|{from}|{to}"));

    internal static byte[] Signed(string purpose, byte[] data) => [.. Encoding.UTF8.GetBytes(purpose + "|"), .. data];
    private static byte[] Raw(ECParameters p) => [4, .. p.Q.X!, .. p.Q.Y!];
    internal static ECParameters Public(byte[] raw) => raw.Length != 65 || raw[0] != 4 ? throw new CryptographicException("key")
        : new() { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = raw[1..33], Y = raw[33..] } };

    public void Dispose() { _sign.Dispose(); _dh.Dispose(); }
}
