using System.Runtime.InteropServices;

namespace IndexNode;

/// <summary>
/// The "sign-v1" search codes of the MetaCLIP vectors (owner test 2026-12-10): one bit per dimension (bit d = v[d] &gt; 0 on the stored float16 value, no mean), 64 bytes a frame for 512 dims.
/// The first pass scores the float query against the +-1 code through a 64 x 256 lookup table (an asymmetric scan); the caller reranks the best N with the full vectors.
/// To change the scheme add a new name and a branch in <see cref="Encode"/>: records name their scheme, so old and new codes never mix.
/// </summary>
public static class ClipCodes
{
    public const string Scheme = "sign-v1";
    public static int RowBytes(int dim) => (dim + 7) / 8;

    /// <summary>The codes of <paramref name="n"/> rows of <paramref name="dim"/> float16 values (little-endian bytes).</summary>
    public static byte[] Encode(string scheme, ReadOnlySpan<byte> f16, int n, int dim)
    {
        if (scheme != Scheme) throw new ArgumentException($"unknown code scheme '{scheme}' (known: {Scheme})");
        if (f16.Length != (long)n * dim * 2) throw new ArgumentException($"{n} rows of {dim} want {(long)n * dim * 2} bytes, got {f16.Length}");
        var vec = MemoryMarshal.Cast<byte, Half>(f16);
        int cb = RowBytes(dim); var codes = new byte[(long)n * cb];
        for (int r = 0; r < n; r++)
        {
            var row = vec.Slice(r * dim, dim); long o = (long)r * cb;
            for (int d = 0; d < dim; d++) if ((float)row[d] > 0f) codes[o + (d >> 3)] |= (byte)(1 << (d & 7));
        }
        return codes;
    }

    /// <summary>lut[b*256+v] = sum over the bits j of byte value v of (+q[8b+j] if set else -q[8b+j]).</summary>
    public static float[] Lut(float[] q, int dim)
    {
        int cb = RowBytes(dim); var lut = new float[cb * 256];
        for (int b = 0; b < cb; b++)
            for (int v = 0; v < 256; v++)
            {
                float s = 0;
                for (int j = 0; j < 8; j++) { int d = b * 8 + j; if (d >= dim) break; s += ((v >> j) & 1) != 0 ? q[d] : -q[d]; }
                lut[b * 256 + v] = s;
            }
        return lut;
    }

    public static float Score(ReadOnlySpan<byte> row, float[] lut)
    {
        float acc = 0; for (int i = 0; i < row.Length; i++) acc += lut[i * 256 + row[i]]; return acc;
    }

    /// <summary>The n best rows by score (unordered).</summary>
    public static int[] Top(float[] score, int n, int count)
    {
        count = Math.Min(count, n); var heap = new PriorityQueue<int, float>(count + 1);
        for (int r = 0; r < n; r++)
        {
            if (heap.Count < count) heap.Enqueue(r, score[r]);
            else if (heap.TryPeek(out _, out var min) && score[r] > min) heap.EnqueueDequeue(r, score[r]);
        }
        var res = new int[heap.Count]; for (int i = 0; heap.Count > 0; i++) res[i] = heap.Dequeue();
        return res;
    }
}
