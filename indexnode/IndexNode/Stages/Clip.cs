using System.Diagnostics;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace IndexNode;

/// <summary>
/// The clip step (owner 2026-12-10): MetaCLIP 2 B/32 (facebook/metaclip-2-worldwide-b32, 512 dims) image embeddings of every stored 1 fps frame, and its text tower for search.
/// Preprocessing is what drama-index/clip-metaclip2/clip_build.py did for the 104-drama test: the shortest side to 224 (bicubic), a centre crop of 224 x 224, (x/255 - mean) / std with the CLIP mean and std;
/// the image features are L2-normalised and kept as float16. The step's output lives in block-blob segments (<see cref="ClipSegments"/>); SigLIP 2 stays only in <see cref="Siglip"/> for the cast step's mask prompts.
/// </summary>
public static class Clip
{
    public const string ModelId = Models.MetaClipModelId;
    public const int Size = 224, Dim = 512, TextLength = 77;
    public const double ShotCosine = 0.92;
    public const string Preprocessing = "shortest side to 224 (bicubic), centre crop 224x224, rgb, (x/255-mean)/std, mean=[0.48145466,0.4578275,0.40821073] std=[0.26862954,0.26130258,0.27577711]";
    static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f], Std = [0.26862954f, 0.26130258f, 0.27577711f];

    public static byte[] ToF16Bytes(IReadOnlyList<float[]> rows)
    {
        var b = new byte[rows.Count * Dim * 2]; int o = 0;
        foreach (var r in rows) for (int i = 0; i < Dim; i++) { BitConverter.TryWriteBytes(b.AsSpan(o, 2), (Half)r[i]); o += 2; }
        return b;
    }

    public static float[][] FromF16Bytes(byte[] b)
    {
        int n = b.Length / (Dim * 2);
        var rows = new float[n][];
        for (int r = 0; r < n; r++) { rows[r] = new float[Dim]; for (int i = 0; i < Dim; i++) rows[r][i] = (float)BitConverter.ToHalf(b, (r * Dim + i) * 2); }
        return rows;
    }

    public static float Dot(float[] a, float[] b) { float s = 0; for (int i = 0; i < a.Length; i++) s += a[i] * b[i]; return s; }

    /// <summary>The video filter of one stored frame: shortest side to 224 (bicubic), then the centre 224 x 224 (what clip_build.py's prep() does).</summary>
    public static string Filter() => "scale=w='if(gte(iw,ih),-1,224)':h='if(gte(iw,ih),224,-1)':flags=bicubic,crop=224:224";

    static void Fill(DenseTensor<float> t, int row, byte[] rgb)
    {
        var tb = t.Buffer.Span; int plane = Size * Size, baseI = row * 3 * plane;
        for (int i = 0; i < plane; i++) for (int c = 0; c < 3; c++) tb[baseI + c * plane + i] = (rgb[i * 3 + c] / 255f - Mean[c]) / Std[c];
    }

    /// <summary>Embeds the frames already extracted by the frames step (frames/000000.jpg ...): they are not decoded from the video again. Rows are L2-normalised float16, one per frame.</summary>
    public static async Task<byte[]> EmbedFramesAsync(Tools tools, string visionModel, string framesDir, int count, int threads, Action<string> progress, CancellationToken ct)
    {
        var ffmpeg = await tools.FfmpegAsync(ct);
        var session = OrtOptions.Shared(visionModel, threads);
        var inputName = session.InputMetadata.Keys.First();
        var psi = new ProcessStartInfo(ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-start_number", "0", "-framerate", "1", "-i", Path.Combine(framesDir, "%06d.jpg"),
            "-frames:v", count.ToString(), "-vf", Filter(), "-f", "rawvideo", "-pix_fmt", "rgb24", "-" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => Proc.Kill(p));
        var err = p.StandardError.ReadToEndAsync();
        var rows = new List<float[]>(count);
        var stats = new StepStats("clip"); int fb = Size * Size * 3, batch = OrtOptions.Batch(32, 128); var buf = new byte[fb];
        var stream = p.StandardOutput.BaseStream;
        while (rows.Count < count)
        {
            int n = Math.Min(batch, count - rows.Count), got = 0;
            var t = new DenseTensor<float>([n, 3, Size, Size]);
            using (stats.Phase("decode+prep"))
            for (; got < n; got++)
            {
                int off = 0;
                while (off < fb) { int k = await stream.ReadAsync(buf.AsMemory(off, fb - off), ct); if (k == 0) break; off += k; }
                if (off < fb) break;
                Fill(t, got, buf);
            }
            if (got == 0) break;
            if (got < n) t = new DenseTensor<float>(t.Buffer.Slice(0, got * 3 * Size * Size), [got, 3, Size, Size]);
            ct.ThrowIfCancellationRequested();
            using var res = stats.Time("model", () => session.Run([NamedOnnxValue.CreateFromTensor(inputName, t)]));
            var o = res.First().AsTensor<float>();   // image_embeds: the projected features, not yet normalised
            for (int i = 0; i < got; i++) { var row = new float[Dim]; for (int d = 0; d < Dim; d++) row[d] = o[i, d]; Sscd.L2Normalize(row); rows.Add(row); }
            progress($"{rows.Count}/{count} frames");
            if (got < n) break;
        }
        await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        stats.Log(rows.Count, "frames", Math.Max(1, threads));
        if (rows.Count != count) throw new InvalidOperationException($"clip: expected {count} frames, decoded {rows.Count}. {(await err).Trim()}");
        return ToF16Bytes(rows);
    }

    /// <summary>XLM-R ids as the HF tokenizer makes them: &lt;s&gt;=0, the sentencepiece ids shifted by one (fairseq), unknown=3, &lt;/s&gt;=2, padded with 1 to 77; the mask is 1 over the real tokens.</summary>
    public static (long[] Ids, long[] Mask) Tokenize(SentencePieceTokenizer tok, string text)
    {
        var ids = new List<long> { 0 };
        foreach (var i in tok.EncodeToIds(text.Trim(), addBeginningOfSentence: false, addEndOfSentence: false)) ids.Add(i == 0 ? 3 : i + 1);
        if (ids.Count > TextLength - 1) ids = ids.Take(TextLength - 1).ToList();
        ids.Add(2); int real = ids.Count;
        while (ids.Count < TextLength) ids.Add(1);
        return ([.. ids], Enumerable.Range(0, TextLength).Select(i => i < real ? 1L : 0L).ToArray());
    }

    public static SentencePieceTokenizer LoadTokenizer(string modelPath)
    {
        using var fs = File.OpenRead(modelPath);
        return SentencePieceTokenizer.Create(fs, addBeginningOfSentence: false, addEndOfSentence: false);
    }

    /// <summary>The token-embedding table (fp16, row-major, 901,629 x 512): memory-mapped, a query reads its (at most 77) rows by byte range; nothing of it is held in RAM.</summary>
    public sealed class TokenTable : IDisposable
    {
        public const int Dim = 512; public const long Rows = 901_629;
        readonly System.IO.MemoryMappedFiles.MemoryMappedFile mmf; readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor view;
        public TokenTable(string path)
        {
            if (new FileInfo(path).Length != Rows * Dim * 2) throw new InvalidDataException($"{path}: not a {Rows} x {Dim} fp16 table");
            mmf = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
            view = mmf.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        }
        /// <summary>Row-per-token embeddings as float32, [ids.Length * 512].</summary>
        public float[] Lookup(long[] ids)
        {
            var o = new float[ids.Length * Dim]; var row = new Half[Dim];
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] < 0 || ids[i] >= Rows) throw new ArgumentOutOfRangeException(nameof(ids), $"token id {ids[i]}");
                view.ReadArray(ids[i] * Dim * 2, row, 0, Dim);
                for (int d = 0; d < Dim; d++) o[i * Dim + d] = (float)row[d];
            }
            return o;
        }
        public void Dispose() { view.Dispose(); mmf.Dispose(); }
    }

    /// <summary>Byte layout of the token tables for range readers (the Worker): no header, fixed row size, row i at i * RowSize, id = row. fp16 row = 512 LE halves (1024 bytes); int8 row = float32 LE scale + 512 int8 (516 bytes), value = scale * int8.</summary>
    public static class TokenRows
    {
        public const int Fp16RowSize = TokenTable.Dim * 2, Int8RowSize = 4 + TokenTable.Dim;
        public static long Offset(long id, bool int8) => id * (int8 ? Int8RowSize : Fp16RowSize);
        /// <summary>The rows of ids as float32 [ids.Length * 512], each read with one range call (offset, length) -> bytes.</summary>
        public static float[] Read(Func<long, int, byte[]> range, long[] ids, bool int8)
        {
            var o = new float[ids.Length * TokenTable.Dim]; int size = int8 ? Int8RowSize : Fp16RowSize;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ids[i] < 0 || ids[i] >= TokenTable.Rows) throw new ArgumentOutOfRangeException(nameof(ids), $"token id {ids[i]}");
                var b = range(Offset(ids[i], int8), size); if (b.Length != size) throw new InvalidDataException("short range read");
                if (int8) { float s = BitConverter.ToSingle(b, 0); for (int d = 0; d < TokenTable.Dim; d++) o[i * TokenTable.Dim + d] = s * (sbyte)b[4 + d]; }
                else for (int d = 0; d < TokenTable.Dim; d++) o[i * TokenTable.Dim + d] = (float)BitConverter.ToHalf(b, d * 2);
            }
            return o;
        }
    }

    /// <summary>The table file that goes with a text body model: in the same folder.</summary>
    public static string TablePathNextTo(string textBodyModel) => Path.Combine(Path.GetDirectoryName(textBodyModel)!, Models.MetaClipTokenTable.File);

    /// <summary>One query through an open text-body session (token_embeds 1 x 77 x 512 from the table + attention_mask -> text_embeds), L2-normalised.</summary>
    public static float[] EmbedText(InferenceSession session, TokenTable table, SentencePieceTokenizer tok, string text)
    {
        var (ids, mask) = Tokenize(tok, text);
        using var r = session.Run([NamedOnnxValue.CreateFromTensor("token_embeds", new DenseTensor<float>(table.Lookup(ids), [1, TextLength, TokenTable.Dim])), NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, [1, TextLength]))]);
        var o = r.First().AsTensor<float>(); var v = new float[o.Dimensions[^1]];
        for (int i = 0; i < v.Length; i++) v[i] = o[0, i];
        Sscd.L2Normalize(v);
        return v;
    }

    /// <summary>One-off text embedding for the CLI (the table sits beside the body model).</summary>
    public static float[] EmbedText(string textModel, SentencePieceTokenizer tok, string text, int threads = 0)
    {
        // plain options, not OrtOptions.Make: its session.x64quantprecision=1 (for SSCD's u8s8 kernels) corrupts this body's fused int8 weights (cosine -0.1 instead of 0.9995, measured)
        using var so = new SessionOptions { IntraOpNumThreads = Math.Max(1, threads), GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        using var s = new InferenceSession(textModel, so);
        using var table = new TokenTable(TablePathNextTo(textModel));
        return EmbedText(s, table, tok, text);
    }

    /// <summary>Shot id per row: a new shot starts where the cosine between neighbouring rows falls below <see cref="ShotCosine"/>.</summary>
    public static int[] ShotIds(IReadOnlyList<float[]> rows, double threshold = ShotCosine)
    {
        var ids = new int[rows.Count]; int shot = 0;
        for (int i = 1; i < rows.Count; i++) { if (Dot(rows[i - 1], rows[i]) < threshold) shot++; ids[i] = shot; }
        return ids;
    }

    public static string Stamp(double s) { var t = TimeSpan.FromSeconds(Math.Round(s)); return $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"; }

    public sealed record Hit(int Row, double T, float Score, int Shot, int ShotFrames);

    /// <summary>Best frame per shot, by score: neighbouring frames of one shot count once.</summary>
    public static List<Hit> Search(IReadOnlyList<float[]> rows, IReadOnlyList<double> times, float[] query, int top)
    {
        var shots = ShotIds(rows);
        var best = new Dictionary<int, (int Row, float Score)>(); var size = new Dictionary<int, int>();
        for (int i = 0; i < rows.Count; i++)
        {
            var s = Dot(rows[i], query);
            size[shots[i]] = size.GetValueOrDefault(shots[i]) + 1;
            if (!best.TryGetValue(shots[i], out var b) || s > b.Score) best[shots[i]] = (i, s);
        }
        return best.OrderByDescending(kv => kv.Value.Score).Take(top).Select(kv => new Hit(kv.Value.Row, times[kv.Value.Row], kv.Value.Score, kv.Key, size[kv.Key])).ToList();
    }
}
