using System.Buffers.Binary;
using System.Text;

namespace XStream.Core.Steam;

/// <summary>
/// One map in a binary VDF file: its entries in file order. Keys are matched without regard to case (Steam has
/// written both "AppName" and "appname" over the years), but are written back exactly as they were read.
/// Values are <see cref="VdfMap"/>, <see cref="string"/>, <see cref="int"/>, or <see cref="VdfRaw"/> for the rarer
/// types Steam uses elsewhere (kept byte for byte, so a file round-trips unchanged).
/// </summary>
public sealed class VdfMap
{
    public List<KeyValuePair<string, object>> Entries { get; } = [];

    public object? this[string key]
    {
        get => Entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
        set
        {
            int i = Entries.FindIndex(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (value is null) { if (i >= 0) Entries.RemoveAt(i); return; }
            BinaryVdf.CheckValue(value);
            if (i >= 0) Entries[i] = new(Entries[i].Key, value); // keep the file's own spelling of the key
            else Entries.Add(new(key, value));
        }
    }

    public string? String(string key) => this[key] as string;
    public int? Int(string key) => this[key] is int i ? i : null;
    public VdfMap? Map(string key) => this[key] as VdfMap;
}

/// <summary>A value of a type Vexel doesn't need to understand: its type byte and the bytes that followed it.</summary>
public sealed record VdfRaw(byte Type, byte[] Bytes)
{
    public bool Equals(VdfRaw? o) => o is not null && o.Type == Type && o.Bytes.AsSpan().SequenceEqual(Bytes);
    public override int GetHashCode() => HashCode.Combine(Type, Bytes.Length);
}

/// <summary>
/// Steam's binary VDF ("binary KeyValues"), as used by userdata/&lt;id&gt;/config/shortcuts.vdf. Each entry is a type
/// byte, a key (UTF-8, ending in a zero byte), then the value:
///   0x00  a map: entries until 0x08         0x01  a string (UTF-8, zero-terminated)
///   0x02  a 32-bit integer (little-endian)  0x03  a 32-bit float      0x04  a 32-bit pointer
///   0x05  a wide string (UTF-16, two zero bytes at the end)           0x06  a 32-bit colour
///   0x07  a 64-bit unsigned integer         0x0A  a 64-bit integer    0x08  end of the current map
/// The file itself is one map: shortcuts.vdf is 0x00 "shortcuts" { 0x00 "0" { ...first shortcut... } ... } 0x08.
/// Anything else is refused rather than guessed at, so a file Vexel can't read is never rewritten.
/// </summary>
public static class BinaryVdf
{
    private const byte Map = 0x00, Str = 0x01, Int32 = 0x02, Float32 = 0x03, Ptr = 0x04, WStr = 0x05, Color = 0x06,
        UInt64 = 0x07, End = 0x08, Int64 = 0x0A;
    /// <summary>Deeper than any real file; stops a damaged one recursing forever.</summary>
    private const int MaxDepth = 64;

    public static VdfMap Read(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        var root = ReadMap(data, ref pos, 0, top: true);
        // Some writers stop after the last map without the root's own 0x08; anything else left over is damage.
        if (pos != data.Length) throw new InvalidDataException($"Unexpected data after the end (byte {pos} of {data.Length}).");
        return root;
    }

    private static VdfMap ReadMap(ReadOnlySpan<byte> d, ref int pos, int depth, bool top = false)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Maps nested too deeply.");
        var map = new VdfMap();
        while (true)
        {
            if (pos >= d.Length)
            {
                if (top) return map; // the root's closing 0x08 is optional
                throw new InvalidDataException("The file ends in the middle of a map.");
            }
            byte type = d[pos++];
            if (type == End) return map;
            string key = ReadString(d, ref pos);
            object value = type switch
            {
                Map => ReadMap(d, ref pos, depth + 1),
                Str => ReadString(d, ref pos),
                Int32 => BinaryPrimitives.ReadInt32LittleEndian(Take(d, ref pos, 4)),
                Float32 or Ptr or Color => new VdfRaw(type, Take(d, ref pos, 4).ToArray()),
                UInt64 or Int64 => new VdfRaw(type, Take(d, ref pos, 8).ToArray()),
                WStr => new VdfRaw(type, ReadWide(d, ref pos)),
                _ => throw new InvalidDataException($"Unknown value type 0x{type:X2} at byte {pos - 1}."),
            };
            map.Entries.Add(new(key, value));
        }
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> d, ref int pos, int n)
    {
        if (pos + n > d.Length) throw new InvalidDataException("The file ends in the middle of a value.");
        var s = d.Slice(pos, n);
        pos += n;
        return s;
    }

    private static string ReadString(ReadOnlySpan<byte> d, ref int pos)
    {
        int end = d[pos..].IndexOf((byte)0);
        if (end < 0) throw new InvalidDataException("A string runs off the end of the file.");
        string s = Encoding.UTF8.GetString(d.Slice(pos, end));
        pos += end + 1;
        return s;
    }

    /// <summary>A wide string's bytes, including its two-byte terminator.</summary>
    private static byte[] ReadWide(ReadOnlySpan<byte> d, ref int pos)
    {
        for (int i = pos; i + 1 < d.Length; i += 2)
            if (d[i] == 0 && d[i + 1] == 0)
            {
                var bytes = d[pos..(i + 2)].ToArray();
                pos = i + 2;
                return bytes;
            }
        throw new InvalidDataException("A wide string runs off the end of the file.");
    }

    public static byte[] Write(VdfMap root)
    {
        using var ms = new MemoryStream();
        WriteEntries(ms, root, 0);
        ms.WriteByte(End);
        return ms.ToArray();
    }

    private static void WriteEntries(Stream s, VdfMap map, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("Maps nested too deeply.");
        foreach (var (key, value) in map.Entries)
        {
            switch (value)
            {
                case VdfMap m: s.WriteByte(Map); WriteString(s, key); WriteEntries(s, m, depth + 1); s.WriteByte(End); break;
                case string str: s.WriteByte(Str); WriteString(s, key); WriteString(s, str); break;
                case int i:
                    s.WriteByte(Int32); WriteString(s, key);
                    Span<byte> b = stackalloc byte[4];
                    BinaryPrimitives.WriteInt32LittleEndian(b, i);
                    s.Write(b);
                    break;
                case VdfRaw raw: s.WriteByte(raw.Type); WriteString(s, key); s.Write(raw.Bytes); break;
                default: throw new InvalidDataException($"Can't write a {value?.GetType().Name ?? "null"} value ({key}).");
            }
        }
    }

    private static void WriteString(Stream s, string text)
    {
        // A zero byte inside would end the string early and shift everything after it.
        if (text.Contains('\0')) throw new InvalidDataException("Text can't contain a zero character.");
        s.Write(Encoding.UTF8.GetBytes(text));
        s.WriteByte(0);
    }

    internal static void CheckValue(object value)
    {
        if (value is not (VdfMap or string or int or VdfRaw)) throw new ArgumentException($"Binary VDF can't hold a {value.GetType().Name}.");
        if (value is string s && s.Contains('\0')) throw new ArgumentException("Text can't contain a zero character.");
    }
}
