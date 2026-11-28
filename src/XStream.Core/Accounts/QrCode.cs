using System.Text;

namespace XStream.Core.Accounts;

/// <summary>How much of a QR code can be damaged and still read: about 7% (L), 15% (M), 25% (Q), 30% (H).</summary>
public enum QrEcc { L, M, Q, H }

/// <summary>
/// A QR code (ISO/IEC 18004, byte mode, versions 1-40), for "sign in with your phone": the phone's camera opens the
/// sign-in page. Self-written so Vexel needs no package for it. Follows the standard's steps: data bits, Reed-Solomon
/// error correction per block, interleaving, the fixed patterns, the zigzag placement, then the mask with the lowest
/// penalty. <see cref="this[int, int]"/> is true for a dark module; draw it with a quiet zone of 4 modules around it.
/// </summary>
public sealed class QrCode
{
    public int Version { get; }
    public int Size { get; }
    public QrEcc Ecc { get; }
    public int Mask { get; }

    private readonly bool[,] _dark;
    private readonly bool[,] _function;

    /// <summary>Dark (true) or light at column <paramref name="x"/>, row <paramref name="y"/>.</summary>
    public bool this[int x, int y] => _dark[y, x];

    /// <summary>
    /// The smallest code that holds the text (UTF-8) at <paramref name="ecc"/> or better: when the same size has room
    /// for more error correction it gets it, which helps a phone read it off a TV across the room.
    /// </summary>
    public static QrCode Encode(string text, QrEcc ecc = QrEcc.M) => Encode(Encoding.UTF8.GetBytes(text), ecc);

    public static QrCode Encode(byte[] data, QrEcc ecc = QrEcc.M)
    {
        int version = 1;
        for (; ; version++)
        {
            if (version > 40) throw new ArgumentException("Too much data for a QR code.");
            if (DataBits(version, data.Length) <= DataCodewords(version, ecc) * 8) break;
        }
        foreach (var better in new[] { QrEcc.M, QrEcc.Q, QrEcc.H })
            if (better > ecc && DataBits(version, data.Length) <= DataCodewords(version, better) * 8) ecc = better;
        return new QrCode(version, ecc, data);
    }

    private static int CountBits(int version) => version <= 9 ? 8 : 16;
    private static int DataBits(int version, int length) => 4 + CountBits(version) + length * 8;

    private QrCode(int version, QrEcc ecc, byte[] data)
    {
        Version = version;
        Ecc = ecc;
        Size = version * 4 + 17;
        _dark = new bool[Size, Size];
        _function = new bool[Size, Size];

        DrawFunctionPatterns();
        DrawCodewords(AddEccAndInterleave(DataCodewordsFor(data)));

        // The mask with the lowest penalty (each is tried, then undone: XOR twice is nothing).
        int best = 0, bestPenalty = int.MaxValue;
        for (int m = 0; m < 8; m++)
        {
            ApplyMask(m);
            DrawFormatBits(m);
            int p = Penalty();
            if (p < bestPenalty) { best = m; bestPenalty = p; }
            ApplyMask(m);
        }
        Mask = best;
        ApplyMask(best);
        DrawFormatBits(best);
    }

    // ---- Data -------------------------------------------------------------------------------------------------

    private byte[] DataCodewordsFor(byte[] data)
    {
        var bits = new List<bool>();
        void Put(int value, int count) { for (int i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0); }
        Put(0b0100, 4); // byte mode
        Put(data.Length, CountBits(Version));
        foreach (var b in data) Put(b, 8);
        int capacity = DataCodewords(Version, Ecc) * 8;
        Put(0, Math.Min(4, capacity - bits.Count)); // terminator
        Put(0, (8 - bits.Count % 8) % 8);
        for (int pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Put(pad, 8);
        var bytes = new byte[bits.Count / 8];
        for (int i = 0; i < bits.Count; i++) if (bits[i]) bytes[i >> 3] |= (byte)(0x80 >> (i & 7));
        return bytes;
    }

    /// <summary>Splits the data into blocks, adds each block's error correction, and interleaves them (data first, then ECC).</summary>
    private byte[] AddEccAndInterleave(byte[] data)
    {
        int blocks = EccBlocks[(int)Ecc][Version], eccLen = EccPerBlock[(int)Ecc][Version];
        int raw = RawDataModules(Version) / 8;
        int shortBlocks = blocks - raw % blocks, shortLen = raw / blocks;
        var divisor = RsDivisor(eccLen);
        var all = new List<byte[]>();
        for (int i = 0, k = 0; i < blocks; i++)
        {
            int len = shortLen - eccLen + (i < shortBlocks ? 0 : 1);
            var dat = data.AsSpan(k, len).ToArray();
            k += len;
            var ecc = RsRemainder(dat, divisor);
            // A short block gets a placeholder so all blocks line up; it's skipped below.
            var block = new byte[shortLen + 1];
            dat.CopyTo(block, 0);
            ecc.CopyTo(block, shortLen + 1 - eccLen);
            all.Add(block);
        }
        var result = new List<byte>(raw);
        for (int i = 0; i < shortLen + 1; i++)
            for (int j = 0; j < all.Count; j++)
                if (i != shortLen - eccLen || j >= shortBlocks) result.Add(all[j][i]);
        return result.ToArray();
    }

    private void DrawCodewords(byte[] data)
    {
        int i = 0;
        for (int right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5; // the vertical timing pattern
            for (int vert = 0; vert < Size; vert++)
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    bool upward = ((right + 1) & 2) == 0;
                    int y = upward ? Size - 1 - vert : vert;
                    if (_function[y, x] || i >= data.Length * 8) continue;
                    _dark[y, x] = ((data[i >> 3] >> (7 - (i & 7))) & 1) != 0;
                    i++;
                }
        }
    }

    // ---- Fixed patterns ---------------------------------------------------------------------------------------

    private void Set(int x, int y, bool dark) { _dark[y, x] = dark; _function[y, x] = true; }

    private void DrawFunctionPatterns()
    {
        for (int i = 0; i < Size; i++) { Set(6, i, i % 2 == 0); Set(i, 6, i % 2 == 0); } // timing
        Finder(3, 3); Finder(Size - 4, 3); Finder(3, Size - 4);
        var align = AlignmentPositions(Version);
        int n = align.Length;
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                if (!(i == 0 && j == 0 || i == 0 && j == n - 1 || i == n - 1 && j == 0)) Alignment(align[i], align[j]);
        DrawFormatBits(0); // placeholder: marks the format areas as fixed
        DrawVersion();
    }

    private void Finder(int cx, int cy)
    {
        for (int dy = -4; dy <= 4; dy++)
            for (int dx = -4; dx <= 4; dx++)
            {
                int d = Math.Max(Math.Abs(dx), Math.Abs(dy)), x = cx + dx, y = cy + dy;
                if (x >= 0 && x < Size && y >= 0 && y < Size) Set(x, y, d != 2 && d != 4);
            }
    }

    private void Alignment(int cx, int cy)
    {
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++) Set(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    /// <summary>The format: error correction level and mask, with its BCH(15,5) check, twice (beside two finders).</summary>
    private void DrawFormatBits(int mask)
    {
        int bits = FormatBits(Ecc, mask);
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (int i = 0; i <= 5; i++) Set(8, i, Bit(i));
        Set(8, 7, Bit(6)); Set(8, 8, Bit(7)); Set(7, 8, Bit(8));
        for (int i = 9; i < 15; i++) Set(14 - i, 8, Bit(i));
        for (int i = 0; i < 8; i++) Set(Size - 1 - i, 8, Bit(i));
        for (int i = 8; i < 15; i++) Set(8, Size - 15 + i, Bit(i));
        Set(8, Size - 8, true); // the dark module
    }

    /// <summary>The 15 format bits for a level and mask (public for tests).</summary>
    public static int FormatBits(QrEcc ecc, int mask)
    {
        int data = (ecc switch { QrEcc.L => 1, QrEcc.M => 0, QrEcc.Q => 3, _ => 2 }) << 3 | mask;
        int rem = data;
        for (int i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return (data << 10 | rem) ^ 0x5412;
    }

    private void DrawVersion()
    {
        if (Version < 7) return;
        int rem = Version;
        for (int i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        long bits = (long)Version << 12 | (long)rem;
        for (int i = 0; i < 18; i++)
        {
            bool bit = ((bits >> i) & 1) != 0;
            int a = Size - 11 + i % 3, b = i / 3;
            Set(a, b, bit); Set(b, a, bit);
        }
    }

    // ---- Masks ------------------------------------------------------------------------------------------------

    private static bool MaskHit(int mask, int x, int y) => mask switch
    {
        0 => (x + y) % 2 == 0,
        1 => y % 2 == 0,
        2 => x % 3 == 0,
        3 => (x + y) % 3 == 0,
        4 => (x / 3 + y / 2) % 2 == 0,
        5 => x * y % 2 + x * y % 3 == 0,
        6 => (x * y % 2 + x * y % 3) % 2 == 0,
        _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
    };

    private void ApplyMask(int mask)
    {
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                if (!_function[y, x] && MaskHit(mask, x, y)) _dark[y, x] = !_dark[y, x];
    }

    /// <summary>The standard's penalty: long runs, 2x2 blocks, finder look-alikes, and a dark/light imbalance.</summary>
    private int Penalty()
    {
        int p = 0;
        for (int pass = 0; pass < 2; pass++)
            for (int a = 0; a < Size; a++)
            {
                int run = 1;
                for (int b = 1; b <= Size; b++)
                {
                    bool same = b < Size && At(pass, a, b) == At(pass, a, b - 1);
                    if (same) { run++; continue; }
                    if (run >= 5) p += 3 + run - 5;
                    run = 1;
                }
                for (int b = 0; b + 11 <= Size; b++)
                {
                    bool core = At(pass, a, b + 4) && !At(pass, a, b + 5) && At(pass, a, b + 6) && At(pass, a, b + 7) && At(pass, a, b + 8) && !At(pass, a, b + 9) && At(pass, a, b + 10);
                    bool before = !At(pass, a, b) && !At(pass, a, b + 1) && !At(pass, a, b + 2) && !At(pass, a, b + 3);
                    // 1011101 then 0000
                    bool core2 = At(pass, a, b) && !At(pass, a, b + 1) && At(pass, a, b + 2) && At(pass, a, b + 3) && At(pass, a, b + 4) && !At(pass, a, b + 5) && At(pass, a, b + 6);
                    bool after = !At(pass, a, b + 7) && !At(pass, a, b + 8) && !At(pass, a, b + 9) && !At(pass, a, b + 10);
                    if (core && before) p += 40;
                    if (core2 && after) p += 40;
                }
            }
        int dark = 0;
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                if (_dark[y, x]) dark++;
                if (x + 1 < Size && y + 1 < Size && _dark[y, x] == _dark[y, x + 1] && _dark[y, x] == _dark[y + 1, x] && _dark[y, x] == _dark[y + 1, x + 1]) p += 3;
            }
        int total = Size * Size;
        p += ((Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1) * 10;
        return p;
    }

    /// <summary>Rows (pass 0) or columns (pass 1).</summary>
    private bool At(int pass, int a, int b) => pass == 0 ? _dark[a, b] : _dark[b, a];

    // ---- Tables and Reed-Solomon ------------------------------------------------------------------------------

    /// <summary>Where the alignment patterns' centres go, across and down (public for tests).</summary>
    public static int[] AlignmentPositions(int version)
    {
        if (version == 1) return [];
        int n = version / 7 + 2;
        int step = version == 32 ? 26 : (version * 4 + n * 2 + 1) / (n * 2 - 2) * 2;
        var result = new int[n];
        result[0] = 6;
        for (int i = n - 1, pos = version * 4 + 10; i >= 1; i--, pos -= step) result[i] = pos;
        return result;
    }

    /// <summary>Modules left for data and error correction once the fixed patterns are drawn (public for tests).</summary>
    public static int RawDataModules(int version)
    {
        int result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            int n = version / 7 + 2;
            result -= (25 * n - 10) * n - 55;
            if (version >= 7) result -= 36;
        }
        return result;
    }

    /// <summary>Data codewords (bytes) a version holds at a level.</summary>
    public static int DataCodewords(int version, QrEcc ecc) =>
        RawDataModules(version) / 8 - EccPerBlock[(int)ecc][version] * EccBlocks[(int)ecc][version];

    /// <summary>Error correction codewords per block, by level then version (index 0 unused). From the standard's table 9.</summary>
    public static readonly int[][] EccPerBlock =
    [
        [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
        [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
        [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
    ];

    /// <summary>Error correction blocks, by level then version (index 0 unused).</summary>
    public static readonly int[][] EccBlocks =
    [
        [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
        [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
        [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
        [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81],
    ];

    /// <summary>The generator polynomial for <paramref name="degree"/> ECC bytes (highest power first, leading 1 left out).</summary>
    private static byte[] RsDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (int i = 0; i < degree; i++)
        {
            for (int j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    private static byte[] RsRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            byte factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (int i = 0; i < result.Length; i++) result[i] ^= GfMul(divisor[i], factor);
        }
        return result;
    }

    /// <summary>Multiplication in GF(2^8) with the QR polynomial x^8 + x^4 + x^3 + x^2 + 1 (public for tests).</summary>
    public static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }
}
