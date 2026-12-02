using System.Security.Cryptography;
using System.Text.Json;
using XStream.Core.Security;

namespace XStream.Core.Party;

/// <param name="Name">What they call themselves (they tell you, encrypted, once you're friends).</param>
/// <param name="Accepted">They've been seen online to us, so they've added us too.</param>
public sealed record PartyFriend(string Id, string Name = "", bool Accepted = false);

/// <summary>Your Vexel friends and the people you've blocked: only on this device, in a file encrypted with a key from its secret store.</summary>
public sealed class PartyFriends
{
    private const string FileKey = "party-friends-key";
    private readonly string _file;
    private readonly ISecretStore _secrets;
    private sealed record Saved(List<PartyFriend> Friends, List<string> Blocked);
    private Saved _s;

    public PartyFriends(string file, ISecretStore secrets) { (_file, _secrets) = (file, secrets); _s = Load() ?? new([], []); }

    public IReadOnlyList<PartyFriend> Friends => _s.Friends;
    public IReadOnlyList<string> Blocked => _s.Blocked;
    public PartyFriend? Get(string id) => _s.Friends.FirstOrDefault(f => f.Id == id);
    public bool IsBlocked(string id) => _s.Blocked.Contains(id);

    public void Put(PartyFriend f)
    {
        int i = _s.Friends.FindIndex(x => x.Id == f.Id);
        if (i >= 0) { if (_s.Friends[i] == f) return; _s.Friends[i] = f; } else if (_s.Friends.Count < 500) _s.Friends.Add(f);
        _s.Blocked.Remove(f.Id);
        Save();
    }

    public void Remove(string id) { if (_s.Friends.RemoveAll(f => f.Id == id) > 0) Save(); }
    public void Block(string id) { _s.Friends.RemoveAll(f => f.Id == id); if (!_s.Blocked.Contains(id)) _s.Blocked.Add(id); Save(); }

    /// <summary>Everything about parties on this device: the friends, the blocks and the keys.</summary>
    public void DeleteAll()
    {
        _s = new([], []);
        try { File.Delete(_file); } catch (IOException) { }
        _secrets.Delete(FileKey);
        _secrets.Delete(PartyIdentity.SecretKey);
    }

    private Saved? Load()
    {
        try
        {
            if (!File.Exists(_file) || _secrets.Get(FileKey) is not { } k) return null;
            var d = File.ReadAllBytes(_file);
            if (d.Length < 28) return null;
            var plain = new byte[d.Length - 28];
            using var aes = new AesGcm(Convert.FromBase64String(k), 16);
            aes.Decrypt(d.AsSpan(0, 12), d.AsSpan(28), d.AsSpan(12, 16), plain);
            return JsonSerializer.Deserialize<Saved>(plain);
        }
        catch (Exception e) when (e is IOException or CryptographicException or JsonException or FormatException or UnauthorizedAccessException) { return null; }
    }

    private void Save()
    {
        if (_secrets.Get(FileKey) is not { } k) _secrets.Set(FileKey, k = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var plain = JsonSerializer.SerializeToUtf8Bytes(_s);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var body = new byte[plain.Length];
        using (var aes = new AesGcm(Convert.FromBase64String(k), 16)) aes.Encrypt(nonce, plain, body, tag);
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllBytes(_file + ".tmp", [.. nonce, .. tag, .. body]);
        File.Move(_file + ".tmp", _file, true);
    }
}
