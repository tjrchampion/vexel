namespace XStream.Core.Pc;

/// <summary>
/// Reed–Solomon erasure coding over GF(2^8), as GameStream hosts use it to protect video and audio: a block of
/// <c>D</c> data shards (equal-length packets) gets <c>P</c> parity shards, and any <c>D</c> of the <c>D + P</c> that
/// arrive rebuild the rest.
///
/// The code is systematic (data shards go out unchanged) and its parity rows are a Cauchy matrix:
/// parity j = Σ_i data_i · 1 / ((P + i) xor j), in the field with the primitive polynomial x^8 + x^4 + x^3 + x^2 + 1
/// (0x11D). That is the construction of the widely used "rs.c" Reed–Solomon (after Luigi Rizzo's fec), which the
/// hosts are compatible with. Every byte position is coded independently, so shards can start at any offset as long
/// as all of a block's shards start at the same one.
/// </summary>
public sealed class ReedSolomon
{
    public const int MaxShards = 255;
    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];
    private static readonly byte[] Inverse = new byte[256];

    static ReedSolomon()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++) Exp[i] = Exp[i - 255];
        for (int i = 1; i < 256; i++) Inverse[i] = Exp[255 - Log[i]];
    }

    public static byte Mul(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];
    public static byte Inv(byte a) => a == 0 ? throw new DivideByZeroException() : Inverse[a];

    public int DataShards { get; }
    public int ParityShards { get; }
    private readonly byte[,] _parity; // [P, D]

    public ReedSolomon(int dataShards, int parityShards)
    {
        if (dataShards < 1 || parityShards < 0 || dataShards + parityShards > MaxShards)
            throw new ArgumentOutOfRangeException(nameof(dataShards), $"{dataShards} + {parityShards} shards");
        DataShards = dataShards;
        ParityShards = parityShards;
        _parity = new byte[parityShards, dataShards];
        for (int j = 0; j < parityShards; j++)
            for (int i = 0; i < dataShards; i++)
                _parity[j, i] = Inverse[(parityShards + i) ^ j];
    }

    /// <summary>Row <paramref name="r"/> of the whole code: identity for data shards, the Cauchy rows for parity.</summary>
    private byte Row(int r, int c) => r < DataShards ? (byte)(r == c ? 1 : 0) : _parity[r - DataShards, c];

    /// <summary>Fill shards[D..D+P) from shards[0..D), over <paramref name="offset"/>..offset+length of each.</summary>
    public void Encode(byte[][] shards, int offset, int length)
    {
        for (int j = 0; j < ParityShards; j++)
        {
            var dst = shards[DataShards + j];
            Array.Clear(dst, offset, length);
            for (int i = 0; i < DataShards; i++) MulAdd(dst, shards[i], offset, length, _parity[j, i]);
        }
    }

    public void Encode(byte[][] shards) => Encode(shards, 0, shards[0].Length);

    private static void MulAdd(byte[] dst, byte[] src, int offset, int length, byte k)
    {
        if (k == 0) return;
        if (k == 1) { for (int b = offset; b < offset + length; b++) dst[b] ^= src[b]; return; }
        int lk = Log[k];
        for (int b = offset; b < offset + length; b++)
        {
            byte s = src[b];
            if (s != 0) dst[b] ^= Exp[Log[s] + lk];
        }
    }

    /// <summary>
    /// Rebuild missing data shards (null entries in [0, D)) from whatever is present, over the given byte range.
    /// Missing shards are created with <paramref name="shardLength"/> bytes. Parity shards aren't rebuilt.
    /// False when fewer than D shards are present.
    /// </summary>
    public bool Reconstruct(byte[]?[] shards, int offset, int length, int shardLength)
    {
        if (shards.Length != DataShards + ParityShards) throw new ArgumentException("shard count");
        var missing = new List<int>();
        for (int i = 0; i < DataShards; i++) if (shards[i] is null) missing.Add(i);
        if (missing.Count == 0) return true;
        var rows = new List<int>(DataShards);
        for (int r = 0; r < shards.Length && rows.Count < DataShards; r++) if (shards[r] is not null) rows.Add(r);
        if (rows.Count < DataShards) return false;

        // The D x D matrix taking the original data to the shards we have; its inverse takes them back.
        int n = DataShards;
        var m = new byte[n, n];
        for (int a = 0; a < n; a++)
            for (int c = 0; c < n; c++) m[a, c] = Row(rows[a], c);
        var inv = Invert(m, n);
        foreach (int d in missing)
        {
            var dst = new byte[shardLength];
            for (int a = 0; a < n; a++) MulAdd(dst, shards[rows[a]]!, offset, length, inv[d, a]);
            shards[d] = dst;
        }
        return true;
    }

    public bool Reconstruct(byte[]?[] shards)
    {
        int len = shards.First(s => s is not null)!.Length;
        return Reconstruct(shards, 0, len, len);
    }

    /// <summary>Gauss–Jordan inversion in GF(2^8).</summary>
    private static byte[,] Invert(byte[,] src, int n)
    {
        var a = (byte[,])src.Clone();
        var inv = new byte[n, n];
        for (int i = 0; i < n; i++) inv[i, i] = 1;
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            while (pivot < n && a[pivot, col] == 0) pivot++;
            if (pivot == n) throw new InvalidOperationException("Singular matrix");
            if (pivot != col)
                for (int c = 0; c < n; c++)
                {
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                    (inv[col, c], inv[pivot, c]) = (inv[pivot, c], inv[col, c]);
                }
            byte k = Inverse[a[col, col]];
            for (int c = 0; c < n; c++) { a[col, c] = Mul(a[col, c], k); inv[col, c] = Mul(inv[col, c], k); }
            for (int r = 0; r < n; r++)
            {
                if (r == col || a[r, col] == 0) continue;
                byte f = a[r, col];
                for (int c = 0; c < n; c++) { a[r, c] ^= Mul(f, a[col, c]); inv[r, c] ^= Mul(f, inv[col, c]); }
            }
        }
        return inv;
    }

    /// <summary>Parity shards for <paramref name="data"/> data shards at <paramref name="percent"/>% FEC, as the hosts count them.</summary>
    public static int ParityFor(int data, int percent) =>
        Math.Min(MaxShards - data, (data * percent + 99) / 100);
}
