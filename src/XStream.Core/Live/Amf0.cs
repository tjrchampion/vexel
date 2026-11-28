using System.Buffers.Binary;
using System.Text;

namespace XStream.Core.Live;

/// <summary>
/// AMF0, the value encoding RTMP commands ("connect", "publish", onStatus replies) and FLV metadata use. Only the
/// types those need: number, boolean, string, object, null, undefined and ECMA array (read as a dictionary).
/// Objects are written from an ordered list of pairs, so the bytes are predictable (tests compare them).
/// </summary>
public static class Amf0
{
    private const byte Number = 0, Boolean = 1, String = 2, Object = 3, Null = 5, Undefined = 6, EcmaArray = 8, ObjectEnd = 9,
        StrictArray = 10, Date = 11, LongString = 12;

    /// <summary>Write each value in turn. Supported: double/int/long, bool, string, null, and IEnumerable of (string, object?) pairs (an object).</summary>
    public static byte[] Encode(params object?[] values)
    {
        var ms = new MemoryStream();
        foreach (var v in values) Write(ms, v);
        return ms.ToArray();
    }

    public static void Write(Stream s, object? value)
    {
        switch (value)
        {
            case null: s.WriteByte(Null); break;
            case bool b: s.WriteByte(Boolean); s.WriteByte(b ? (byte)1 : (byte)0); break;
            case string str: s.WriteByte(String); WriteShortString(s, str); break;
            case double or float or int or long or uint:
                s.WriteByte(Number);
                Span<byte> d = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(d, Convert.ToDouble(value));
                s.Write(d);
                break;
            case IEnumerable<(string, object?)> pairs:
                s.WriteByte(Object);
                foreach (var (k, v) in pairs) { WriteShortString(s, k); Write(s, v); }
                s.Write([0, 0, ObjectEnd]);
                break;
            case IEnumerable<KeyValuePair<string, object?>> dict:
                Write(s, dict.Select(kv => (kv.Key, kv.Value)).ToList());
                break;
            default: throw new ArgumentException($"AMF0 can't write {value.GetType().Name}");
        }
    }

    private static void WriteShortString(Stream s, string str)
    {
        var bytes = Encoding.UTF8.GetBytes(str);
        if (bytes.Length > ushort.MaxValue) throw new ArgumentException("String too long for AMF0");
        s.WriteByte((byte)(bytes.Length >> 8)); s.WriteByte((byte)bytes.Length);
        s.Write(bytes);
    }

    /// <summary>
    /// Every value in <paramref name="data"/>: double, bool, string, null, or a Dictionary&lt;string, object?&gt; for an
    /// object or ECMA array. Stops (without throwing) at a type it doesn't know.
    /// </summary>
    public static List<object?> Decode(ReadOnlySpan<byte> data)
    {
        var list = new List<object?>();
        int at = 0;
        while (at < data.Length)
        {
            if (!TryRead(data, ref at, out var v)) break;
            list.Add(v);
        }
        return list;
    }

    private static bool TryRead(ReadOnlySpan<byte> d, ref int at, out object? value)
    {
        value = null;
        if (at >= d.Length) return false;
        byte type = d[at++];
        switch (type)
        {
            case Number:
                if (at + 8 > d.Length) return false;
                value = BinaryPrimitives.ReadDoubleBigEndian(d[at..]); at += 8; return true;
            case Boolean:
                if (at >= d.Length) return false;
                value = d[at++] != 0; return true;
            case String:
                return TryShortString(d, ref at, out value);
            case LongString:
                if (at + 4 > d.Length) return false;
                int n = (int)BinaryPrimitives.ReadUInt32BigEndian(d[at..]); at += 4;
                if (n < 0 || at + n > d.Length) return false;
                value = Encoding.UTF8.GetString(d.Slice(at, n)); at += n; return true;
            case Null or Undefined: return true;
            case Object or EcmaArray:
                if (type == EcmaArray) { if (at + 4 > d.Length) return false; at += 4; } // count hint
                var obj = new Dictionary<string, object?>();
                while (true)
                {
                    if (at + 3 <= d.Length && d[at] == 0 && d[at + 1] == 0 && d[at + 2] == ObjectEnd) { at += 3; break; }
                    if (!TryShortString(d, ref at, out var key)) return false;
                    if (!TryRead(d, ref at, out var v)) return false;
                    obj[(string)key!] = v;
                }
                value = obj; return true;
            case StrictArray:
                if (at + 4 > d.Length) return false;
                int count = (int)BinaryPrimitives.ReadUInt32BigEndian(d[at..]); at += 4;
                var arr = new List<object?>();
                for (int i = 0; i < count; i++) { if (!TryRead(d, ref at, out var v)) return false; arr.Add(v); }
                value = arr; return true;
            case Date:
                if (at + 10 > d.Length) return false;
                value = BinaryPrimitives.ReadDoubleBigEndian(d[at..]); at += 10; return true;
            default: return false;
        }
    }

    private static bool TryShortString(ReadOnlySpan<byte> d, ref int at, out object? value)
    {
        value = null;
        if (at + 2 > d.Length) return false;
        int n = BinaryPrimitives.ReadUInt16BigEndian(d[at..]); at += 2;
        if (at + n > d.Length) return false;
        value = Encoding.UTF8.GetString(d.Slice(at, n)); at += n;
        return true;
    }
}
