namespace IndexNode;

/// <summary>One downloadable model file: pinned URL and sha256, stored in the tools folder.</summary>
public sealed record ModelFile(string Id, string File, string Url, string Sha256, long Size, string License);

/// <summary>The model files the process steps need. Downloaded on first use into the tools folder, verified against the pinned sha256.</summary>
public static class Models
{
    private const string Siglip = "https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/resolve/main/";
    private const string Rapid = "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/";
    private const string SenseVoice = "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/";

    public const string SiglipModelId = "onnx-community/siglip2-base-patch16-224-ONNX";

    public static readonly ModelFile SiglipVision = new("siglip-vision", "siglip2-base-patch16-224.vision_model.onnx", Siglip + "onnx/vision_model.onnx", "c0573e3f4140c3a7c4e9cc5912bd6b26a033b46a6a8e8af26cbea262b163bcad", 371_807_752, "Apache-2.0");
    /// <summary>The fp16 vision tower for the CUDA provider (inputs and outputs stay float32, so the tensor code is the same); halves the memory traffic on a GPU.</summary>
    public static readonly ModelFile SiglipVisionFp16 = new("siglip-vision-fp16", "siglip2-base-patch16-224.vision_model_fp16.onnx", Siglip + "onnx/vision_model_fp16.onnx", "a1959f7bd3993a607e48839f6d01e25b876fe76afda301b028b78eef68aabd95", 186_039_516, "Apache-2.0");
    public static readonly ModelFile SiglipText = new("siglip-text", "siglip2-base-patch16-224.text_model_int8.onnx", Siglip + "onnx/text_model_int8.onnx", "3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400", 283_438_275, "Apache-2.0");
    public static readonly ModelFile SiglipTokenizer = new("siglip-tokenizer", "siglip2-base-patch16-224.tokenizer.model", Siglip + "tokenizer.model", "61a7b147390c64585d6c3543dd6fc636906c9af3865a5548f27f31aee1d4c8e2", 4_241_003, "Apache-2.0");

    private const string DinoRepo = "https://huggingface.co/onnx-community/dinov2-small/resolve/main/onnx/";
    /// <summary>DINOv2-small (Meta, Apache-2.0), fp32: pixel_values [batch,3,H,W] -> last_hidden_state [batch,tokens,384]; the dino step uses token 0 (CLS).</summary>
    public static readonly ModelFile DinoSmall = new("dino-small", "dinov2-small.model.onnx", DinoRepo + "model.onnx", "f22797eabf810a75e41de68d378541ebea372122b25c4ce3ef25ff618250c20a", 88_532_934, "Apache-2.0");
    /// <summary>The int8 export of the same repo (speed experiments only; not what the step writes by default).</summary>
    public static readonly ModelFile DinoSmallInt8 = new("dino-small-int8", "dinov2-small.model_int8.onnx", DinoRepo + "model_int8.onnx", "dfce54a839b491f395c516350ebb4a78f947e9170a6beac0f2bc5638e0f09d61", 24_446_700, "Apache-2.0");

    public static readonly ModelFile OcrDet = new("ocr-det", "ch_PP-OCRv5_det_mobile.onnx", Rapid + "onnx/PP-OCRv5/det/ch_PP-OCRv5_det_mobile.onnx", "4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae", 4_819_576, "Apache-2.0");
    public static readonly ModelFile OcrRec = new("ocr-rec", "ch_PP-OCRv5_rec_mobile.onnx", Rapid + "onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx", "5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5", 16_631_306, "Apache-2.0");
    public static readonly ModelFile OcrDict = new("ocr-dict", "ppocrv5_dict.txt", Rapid + "paddle/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile/ppocrv5_dict.txt", "d1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b", 74_012, "Apache-2.0");

    public static readonly ModelFile AsrModel = new("asr-model", "sensevoice-small.int8.onnx", SenseVoice + "model.int8.onnx", "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51", 239_233_841, "FunASR Model Open Source License 1.1");
    /// <summary>0.13.83: the fp32 SenseVoice, for the CUDA provider (the int8 model runs slower on the card than on the CPU).</summary>
    public static readonly ModelFile AsrModelFp32 = new("asr-model-fp32", "sensevoice-small.fp32.onnx", SenseVoice + "model.onnx", "977016bd9c79f9eb343430b5cc305e07ab64d5212dff41b0dcfa1694bee9a8cb", 937_617_178, "FunASR Model Open Source License 1.1");
    public static readonly ModelFile AsrTokens = new("asr-tokens", "sensevoice-small.tokens.txt", SenseVoice + "tokens.txt", "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc", 315_894, "FunASR Model Open Source License 1.1");
    public static readonly ModelFile Vad = new("silero-vad", "silero_vad.onnx", "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx", "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6", 643_854, "MIT");

    private const string Zoo = "https://github.com/opencv/opencv_zoo/raw/main/models/";
    public static readonly ModelFile YuNetDet = new("face-det", "face_detection_yunet_2023mar.onnx", Zoo + "face_detection_yunet/face_detection_yunet_2023mar.onnx", "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4", 232_589, "MIT (OpenCV zoo YuNet)");
    public static readonly ModelFile SFaceRec = new("face-rec", "face_recognition_sface_2021dec.onnx", Zoo + "face_recognition_sface/face_recognition_sface_2021dec.onnx", "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79", 38_696_353, "Apache-2.0 (OpenCV zoo SFace)");
    private const string Buffalo = "https://huggingface.co/public-data/insightface/resolve/main/models/buffalo_l/";
    public static readonly ModelFile ScrfdDet = new("face-det-buffalo", "buffalo_l.det_10g.onnx", Buffalo + "det_10g.onnx", "5838f7fe053675b1c7a08b633df49e7af5495cee0493c7dcf6697200b85b5b91", 16_923_827, "NON-COMMERCIAL (InsightFace buffalo_l)");
    /// <summary>0.13.23 (cast reembed, a dev tool): InsightFace antelopev2's ResNet-100 ArcFace (glintr100; 112x112 in, 512 out, the same pre-processing as w600k_r50). Hosted as the Immich mirror of antelopev2/glintr100.onnx; the sha256 is what counts.</summary>
    public static readonly ModelFile GlintR100 = new("face-rec-glintr100", "antelopev2.glintr100.onnx", "https://huggingface.co/immich-app/antelopev2/resolve/main/recognition/model.onnx", "4ab1d6435d639628a6f3e5008dd4f929edf4c4124b1a7169e1048f9fef534cdf", 260_665_334, "NON-COMMERCIAL (InsightFace antelopev2)");
    public static readonly ModelFile ArcFaceRec = new("face-rec-buffalo", "buffalo_l.w600k_r50.onnx", Buffalo + "w600k_r50.onnx", "4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43", 174_383_860, "NON-COMMERCIAL (InsightFace buffalo_l)");

    /// <summary>The static QDQ int8 SSCD (per-channel, calibrated on 100 frames at 288x512; 25 MB). Never dynamic quantization: ConvInteger is 11x slower on CPU. The URL is where the file is hosted; the sha256 is what counts (move the file, keep the pin, or set it in the tools folder by hand).</summary>
    public const string SscdInt8Url = "https://github.com/refops-analysis/refops/releases/download/vidtest/sscd_int8_static.onnx";
    public static readonly ModelFile SscdInt8 = new("sscd-int8", "sscd_disc_mixup_int8_static.onnx", SscdInt8Url, "bb79ea725a6ca075ac0395b388d62134040b63f55be7e823bdd26512c77132cf", 25_102_615, "SSCD (CC-BY-NC 4.0, Meta), int8 static QDQ export");

    /// <summary>The fp32 SSCD for the GPU (the static int8 QDQ model is a CPU model: its quantised ops are not all on the CUDA provider).</summary>
    public static readonly ModelFile SscdFp32 = new("sscd-fp32", "sscd_disc_mixup.onnx", "https://github.com/refops-analysis/refops/releases/download/vidtest/sscd.onnx", "37971c6f6bbe318009f886e438458e3ddadbe1fd12958558238044adcf549bda", 98_158_430, "SSCD (CC-BY-NC 4.0, Meta), fp32 export");

    /// <summary>MetaCLIP 2 B/32 (facebook/metaclip-2-worldwide-b32, CC-BY-NC-4.0), the clip step's model (owner 2026-12-10).</summary>
    public const string MetaClipModelId = "facebook/metaclip-2-worldwide-b32";
    /// <summary>The image tower with its projection, fp16 weights and float32 inputs/outputs (pixel_values [n,3,224,224] -> image_embeds [n,512], not normalised), exported by indexnode/scripts/export_metaclip_vision.py. There is no ONNX of it on the hub: the pinned URL is where the export is hosted, the sha256 is what counts (set after the export is published).</summary>
    public static readonly ModelFile MetaClipVision = new("metaclip-vision", "metaclip2-b32.vision_fp16.onnx", "https://github.com/refops-analysis/refops/releases/download/vidtest/metaclip2-b32.vision_fp16.onnx", "55c99446a3d8b22b2874c3663c02637a5bb0a78a6bfdcf5f89310b0e62c64ea2", 175903248, "CC-BY-NC-4.0 (Meta MetaCLIP 2)");

    /// <summary>The text tower split (owner 2026-12-11), exported by indexnode/scripts/export_metaclip_text.py: the transformer body (token_embeds [1,77,512] + attention_mask -> text_embeds, weight-only int8 with per-channel scales via DequantizeLinear, float32 activations; 38.8 MB, cosine >= 0.9995 vs the fp32 body on 50 English + Chinese queries; ORT's dynamic quantization was unusable at 0.38) and the token-embedding table as a plain row-major fp16 file (901,629 x 512, 923 MB) of which a query reads at most 77 rows by byte range. See scripts/METACLIP_TEXT.md.</summary>
    public static readonly ModelFile MetaClipTextBody = new("metaclip-text-body", "metaclip2-b32.text_body_int8.onnx", "https://github.com/refops-analysis/refops/releases/download/vidtest/metaclip2-b32.text_body_int8.onnx", "9da50eac43649139562eb2f0af99b883f74fd5898ca724aeee4278796e33a27e", 38_815_881, "CC-BY-NC-4.0 (Meta MetaCLIP 2)");
    public static readonly ModelFile MetaClipTokenTable = new("metaclip-token-embedding", "metaclip2-b32.token_embedding_fp16.bin", "https://github.com/refops-analysis/refops/releases/download/vidtest/metaclip2-b32.token_embedding_fp16.bin", "156859e356f8c9e56f961bd3537307c6d8249ea6a1eb326fdba2ffc71fbab251", 923_268_096, "CC-BY-NC-4.0 (Meta MetaCLIP 2)");
    public static readonly ModelFile[] ClipText = [MetaClipTextBody, MetaClipTokenTable];

    public static ModelFile SiglipVisionFor => OrtOptions.Cuda ? SiglipVisionFp16 : SiglipVision;

    /// <summary>The clip step's model files (the vision tower; the text tower is only the check server's and `indexnode clip`'s, from the store's model folder).</summary>
    public static readonly ModelFile[] Clip = [MetaClipVision];
    public static readonly ModelFile[] Siglip2 = [SiglipVision, SiglipText, SiglipTokenizer];
    public static readonly ModelFile[] FaceYuNet = [YuNetDet, SFaceRec];
    public static readonly ModelFile[] FaceDefault = [ScrfdDet, ArcFaceRec];
    public static readonly ModelFile[] Ocr = [OcrDet, OcrRec, OcrDict];
    public static readonly ModelFile[] Asr = [AsrModel, AsrTokens, Vad];
    /// <summary>Everything a node needs for every step (the default face models included).</summary>
    public static readonly ModelFile[] All = [SscdInt8, SscdFp32, SiglipVisionFp16, .. Siglip2, .. Clip, .. Ocr, .. Asr, .. FaceDefault];
    /// <summary>0.13.21: what `tools install --models` installs: the default pipeline (SSCD, OCR, ASR, faces). SigLIP (clip) is opt-in since 2026-11-14 and only the old CastStage path and the dev search command use it: `--all` installs it.</summary>
    public static readonly ModelFile[] Default = [SscdInt8, SscdFp32, .. Ocr, .. Asr, .. FaceDefault];
    /// <summary>0.13.21 (`tools install --models serve`): only what `indexnode serve` loads: SSCD int8 and SenseVoice with its tokens (the AI probe is built in).</summary>
    public static readonly ModelFile[] Serve = [SscdInt8, AsrModel, AsrTokens];

    /// <summary>The steps a node can run with the model files it has: a node never claims a job that needs a step it cannot run.</summary>
    public static readonly Dictionary<string, ModelFile[]> ByStep = new() { ["clip"] = Clip, ["dino"] = [DinoSmall], ["ocrsubs"] = Ocr, ["transcribe"] = Asr, ["cast"] = FaceDefault };

    public static string PathOf(ModelFile m, string? dir = null) => Path.Combine(dir ?? NodeConfig.ToolsDir(), "models", m.File);

    public static bool Has(ModelFile m, string? dir = null) => File.Exists(PathOf(m, dir));

    public static bool HasStep(string step, string? dir = null) => !ByStep.TryGetValue(step, out var files) || files.All(f => Has(f, dir));

    /// <summary>Downloads the model (when absent) and returns its path. A file that fails its sha256 is deleted and reported.</summary>
    public static async Task<string> EnsureAsync(ModelFile m, HttpClient http, CancellationToken ct, string? dir = null)
    {
        var path = PathOf(m, dir);
        if (File.Exists(path)) return path;
        // 0.12.0: one download per model file. With --lanes 2 on a fresh machine both lanes asked at once and collided on the .part file; the second now waits and finds the finished file.
        var gate = Locks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(path)) return path;
            Log.Info($"models: downloading {m.File} ({m.Size / 1_000_000} MB)");
            await Fetch.VerifiedAsync(http, m.Url, path, m.Sha256, ct);
            return path;
        }
        finally { gate.Release(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);
    /// <summary>The lock of a model file path (also used for the configured modelUrl download).</summary>
    public static SemaphoreSlim LockOf(string path) => Locks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));

    /// <summary>InsightFace's small pack (det_500m + w600k_mbf), published only inside buffalo_s.zip: downloaded once from InsightFace's own release, checked, and the two models extracted (the zip is then deleted).</summary>
    public static readonly ModelFile BuffaloSZip = new("face-buffalo-s", "buffalo_s.zip", "https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_s.zip", "d85a87f503f691807cd8bb97128bdf7a0660326cd9cd02657127fa978bab8b5e", 127_607_557, "NON-COMMERCIAL (InsightFace buffalo_s)");

    public static async Task<(string Det, string Rec)> EnsureBuffaloSAsync(HttpClient http, CancellationToken ct, string? dir = null)
    {
        var mdir = Path.Combine(dir ?? NodeConfig.ToolsDir(), "models"); string det = Path.Combine(mdir, "buffalo_s.det_500m.onnx"), rec = Path.Combine(mdir, "buffalo_s.w600k_mbf.onnx");
        if (File.Exists(det) && File.Exists(rec)) return (det, rec);
        // 2026-12-13: one extraction at a time in this process, and a part file of its own: the fleet runs several nodes (processes) on one tools folder, and the sample stage now needs these models on every download node
        var gate = Locks.GetOrAdd(Path.GetFullPath(det) + "|buffalo-s", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(det) && File.Exists(rec)) return (det, rec);
            var zip = await EnsureAsync(BuffaloSZip, http, ct, dir);
            using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
                foreach (var (member, dest) in new[] { ("det_500m.onnx", det), ("w600k_mbf.onnx", rec) })
                {
                    var e = z.Entries.FirstOrDefault(x => x.Name == member) ?? throw new InvalidOperationException($"buffalo_s.zip has no {member}");
                    var part = dest + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
                    using (var es = e.Open()) using (var fo = File.Create(part)) es.CopyTo(fo);
                    File.Move(part, dest, true);
                }
            try { File.Delete(zip); } catch (IOException) { }   // another process may be reading it
            return (det, rec);
        }
        finally { gate.Release(); }
    }

    public static async Task EnsureAllAsync(IEnumerable<ModelFile> files, HttpClient http, CancellationToken ct, string? dir = null)
    { foreach (var f in files) await EnsureAsync(f, http, ct, dir); }

    public static IReadOnlyList<string> Status()
    {
        var lines = new List<string>();
        foreach (var (step, files) in ByStep)
            lines.Add($"model {step,-10} " + (files.All(f => Has(f)) ? "installed" : "missing: " + string.Join(", ", files.Where(f => !Has(f)).Select(f => f.File)) + "  (indexnode tools install --models, or downloaded on first use)")
                      + $"  [{files.Sum(f => f.Size) / 1_000_000} MB]");
        return lines;
    }
}
