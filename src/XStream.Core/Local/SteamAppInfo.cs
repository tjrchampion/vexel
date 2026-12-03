using System.Buffers.Binary;
using System.Text;

namespace XStream.Core.Local;

/// <summary>What Steam knows of one of its apps.</summary>
public sealed record SteamApp(string Id, string Name, string Type, string Systems);

/// <summary>
/// Steam's caches of what's in its store and what your account has: appcache/appinfo.vdf (names and kinds) and
/// appcache/packageinfo.vdf (the packages your account has, and the apps in each). Only read; nothing is asked of Steam.
/// Versions 27 to 29 of appinfo, 27 and 28 of packageinfo; anything else gives nothing.
/// </summary>
public static class SteamAppInfo
{
    private const int MaxDepth = 64;

    /// <summary>The apps in appinfo.vdf named in <paramref name="want"/>. Public for tests.</summary>
    public static Dictionary<string, SteamApp> Apps(ReadOnlySpan<byte> d, IReadOnlySet<uint> want)
    {
        var map = new Dictionary<string, SteamApp>();
        if (d.Length < 16) return map;
        uint magic = U32(d, 0);
        if (magic is not (0x07564427 or 0x07564428 or 0x07564429)) return map;
        int p = 8;
        string[]? keys = null;
        if (magic == 0x07564429)
        {
            long at = BinaryPrimitives.ReadInt64LittleEndian(d[8..]);
            p = 16;
            if (at <= 16 || at > d.Length - 4) return map;
            keys = new string[Math.Min(U32(d, (int)at), 1_000_000)];
            int q = (int)at + 4;
            for (int i = 0; i < keys.Length; i++) keys[i] = Str(d, ref q);
        }
        int head = magic == 0x07564427 ? 40 : 60; // what's before the app's own data
        while (p + 8 <= d.Length)
        {
            uint id = U32(d, p), size = U32(d, p + 4);
            if (id == 0) break;
            int start = p + 8;
            if (size > int.MaxValue || start + (long)size > d.Length) break;
            p = start + (int)size;
            if (!want.Contains(id) || size <= head) continue;
            string name = "", type = "", systems = "";
            try
            {
                int q = start + head;
                Walk(d[..p], ref q, keys, 0, (path, value) =>
                {
                    if (path == "appinfo/common/name") name = value;
                    else if (path == "appinfo/common/type") type = value;
                    else if (path == "appinfo/common/oslist") systems = value;
                }, "");
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException) { continue; }
            if (name.Length > 0) map[id.ToString()] = new SteamApp(id.ToString(), name, type.ToLowerInvariant(), systems.ToLowerInvariant());
        }
        return map;
    }

    /// <summary>The app ids in every package of packageinfo.vdf but Steam's own (0). Public for tests.</summary>
    public static HashSet<uint> Packages(ReadOnlySpan<byte> d)
    {
        var apps = new HashSet<uint>();
        if (d.Length < 12) return apps;
        uint magic = U32(d, 0);
        if (magic is not (0x06565527 or 0x06565528)) return apps;
        int head = magic == 0x06565528 ? 32 : 24, p = 8; // a SHA-1, the change number, and (28) a token
        while (p + 4 <= d.Length)
        {
            uint id = U32(d, p);
            if (id == 0xFFFFFFFF) break;
            p += 4 + head;
            var found = new List<uint>();
            try
            {
                Walk(d, ref p, null, 0, (path, value) =>
                {
                    int i = path.IndexOf("/appids/", StringComparison.Ordinal);
                    if (i > 0 && uint.TryParse(value, out uint app)) found.Add(app);
                }, "");
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException) { break; }
            if (id != 0) apps.UnionWith(found);
        }
        return apps;
    }

    /// <summary>Reads one map, telling of its strings and numbers by their path.</summary>
    private static void Walk(ReadOnlySpan<byte> d, ref int p, string[]? keys, int depth, Action<string, string> value, string path)
    {
        if (depth > MaxDepth) throw new InvalidDataException();
        while (true)
        {
            byte type = d[p++];
            if (type is 0x08 or 0x0B) return;
            string key;
            if (keys is null) key = Str(d, ref p);
            else { key = keys[(int)U32(d, p)]; p += 4; }
            string here = path.Length == 0 ? key : path + "/" + key;
            switch (type)
            {
                case 0x00: Walk(d, ref p, keys, depth + 1, value, here); break;
                case 0x01: value(here, Str(d, ref p)); break;
                case 0x02: value(here, BinaryPrimitives.ReadInt32LittleEndian(d[p..]).ToString()); p += 4; break;
                case 0x03 or 0x04 or 0x06: p += 4; break;
                case 0x07 or 0x0A: p += 8; break;
                default: throw new InvalidDataException();
            }
        }
    }

    private static uint U32(ReadOnlySpan<byte> d, int p) => BinaryPrimitives.ReadUInt32LittleEndian(d[p..]);
    private static string Str(ReadOnlySpan<byte> d, ref int p)
    {
        int n = d[p..].IndexOf((byte)0);
        if (n < 0) throw new InvalidDataException();
        string s = Encoding.UTF8.GetString(d.Slice(p, n));
        p += n + 1;
        return s;
    }
}
