using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-13: the download node computes the sample's vectors (vectors.bin + vectors.json under sample/); the check server uses them when the models and settings match, else analyses the segments as before.</summary>
[Collection("path-env")]
public class SampleVectorsTests
{
    static readonly Paths P = new("index-test/");
    static readonly PreCheckSettings S = new();

    // ------------------------------------------------------------------ the node side
    sealed class FakeTools : ITools
    {
        static string SectionStart(IReadOnlyList<string> args) { var s = args.First(x => x.StartsWith("*", StringComparison.Ordinal)); return s[1..s.IndexOf('-')]; }
        public Task<IToolWorkspace> CreateWorkspaceAsync(string name, CancellationToken ct) => Task.FromResult<IToolWorkspace>(new LocalWorkspace(name));
        public async Task<ProcResult> RunAsync(IToolWorkspace ws, string tool, IReadOnlyList<string> args, CancellationToken ct, Action<string>? onStdout = null)
        {
            var dir = ((LocalWorkspace)ws).Dir;
            if (tool == "yt-dlp" && args.Contains("--skip-download")) { await File.WriteAllTextAsync(Path.Combine(dir, "video.info.json"), "{\"duration\":6000,\"description\":\"d\",\"title\":\"t\"}", ct); await File.WriteAllBytesAsync(Path.Combine(dir, "video.jpg"), [1], ct); }
            else if (tool == "yt-dlp") await File.WriteAllBytesAsync(Path.Combine(dir, $"sec-{SectionStart(args)}.mp4"), [1, 2, 3], ct);
            else if (tool == "ffmpeg") await File.WriteAllBytesAsync(Path.Combine(dir, "audio.mka"), [1], ct);
            return new ProcResult(0, "", "");
        }
        public Task<ProcResult> RunYtDlpAsync(IEnumerable<string> args, CancellationToken ct, Action<string>? onStdout = null) => throw new NotSupportedException();
    }

    sealed class FakeVectors(Func<IReadOnlyList<SampleSegment>, SampleVectorsOutput?> make) : ISampleVectors
    {
        public List<IReadOnlyList<SampleSegment>> Seen = [];
        public Task<SampleVectorsOutput?> ComputeAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct)
        {
            foreach (var x in segments) Assert.True(File.Exists(x.Path), "the segment is on the node's disk when the vectors are computed: " + x.Path);
            Seen.Add(segments.ToList()); return Task.FromResult(make(segments));
        }
    }

    static JobContext Ctx(FakeStore store, string id) => new()
    {
        Job = new JobDescriptor { JobId = id, Stage = "sample", Url = "https://www.youtube.com/watch?v=" + id, Priority = 5 }, Stage = "sample", Store = store, Paths = P, NodeId = "node-1", Token = default, ThreadShare = () => 2, Report = (_, _) => { },
    };

    static SampleVectorsOutput Out(IReadOnlyList<SampleSegment> segs)
    {
        var v = new SegmentVectors(Rows(4), 4, segs.Select(x => new PreCheckAnalyzer.SegInfo(x.Position, x.Start, x.End, 2)).ToList(), [1, 2, 3, 4], null, new() { ["frames"] = 1.5, ["sscd"] = 2.5 });
        return SampleVectorsIo.Build(v, Id(), "9.9.9", "node-1", "2026-12-13T00:00:00Z");
    }
    static byte[] Rows(int n) { var b = new byte[n * Sscd.Dim * 2]; for (int i = 0; i < b.Length; i++) b[i] = (byte)(i * 7 + 3); return b; }
    static VectorsIdentity Id(string sscdSha = "aa") => new("sscd_disc_mixup_int8_static", sscdSha, "", "", AiProbe.ModelId, 60, 3, "inprocess-bicubic-v1");

    [Fact]
    public async Task The_node_uploads_vectors_with_the_sample_before_the_marker_and_the_check_entry_still_follows()
    {
        var store = new FakeStore(); var fv = new FakeVectors(Out);
        var stage = new SampleStage(new FakeTools(), store, new DownloadGate(), S) { Vectors = fv };
        var ctx = Ctx(store, "vecvideo01"); await stage.RunAsync(ctx);
        Assert.Single(fv.Seen); Assert.Equal(2, fv.Seen[0].Count);
        foreach (var f in new[] { "sample0.mp4", "sample1.mp4", "audio.mka", "vectors.bin", "vectors.json", "sample.json" }) Assert.NotNull(await store.HeadAsync(P.Video("vecvideo01", "sample/" + f), default));
        var meta = JsonNode.Parse(store[P.Video("vecvideo01", "sample/vectors.json")].Data)!.AsObject();
        Assert.Equal(4 * Sscd.Dim * 2, (int)meta["bin"]!["bytes"]!); Assert.Equal("9.9.9", (string?)meta["nodeVersion"]);
        Assert.Contains(ctx.FollowUps, l => l.T == "add" && l.Stage == "check");   // the queue flow is unchanged
    }

    [Fact]
    public async Task A_node_that_cannot_compute_leaves_the_files_out_and_the_sample_and_check_entry_go_on()
    {
        foreach (var how in new[] { "throws", "null" })
        {
            var store = new FakeStore();
            var fv = new FakeVectors(_ => how == "throws" ? throw new InvalidOperationException("no model") : null);
            var stage = new SampleStage(new FakeTools(), store, new DownloadGate(), S) { Vectors = fv };
            var ctx = Ctx(store, "novec00001"); await stage.RunAsync(ctx);
            Assert.Null(await store.HeadAsync(P.Video("novec00001", "sample/vectors.json"), default)); Assert.Null(await store.HeadAsync(P.Video("novec00001", "sample/vectors.bin"), default));
            Assert.NotNull(await store.HeadAsync(P.Video("novec00001", "sample/sample.json"), default));
            Assert.Contains(ctx.FollowUps, l => l.T == "add" && l.Stage == "check");
        }
    }

    [Fact]
    public async Task A_node_without_a_computer_writes_no_vectors()
    {
        var store = new FakeStore(); var ctx = Ctx(store, "plain00001");
        await new SampleStage(new FakeTools(), store, new DownloadGate(), S).RunAsync(ctx);
        Assert.Null(await store.HeadAsync(P.Video("plain00001", "sample/vectors.json"), default)); Assert.NotNull(await store.HeadAsync(P.Video("plain00001", "sample/sample.json"), default));
    }

    // ------------------------------------------------------------------ the server side
    sealed class VecAnalyzer(VectorsIdentity id) : IPreCheckAnalyzer, IVectorsAnalyzer
    {
        public int FromVectors, FromSegments; public SegmentVectors? Got; public bool SegmentsOnDisk;
        public Task<string?> UnavailableAsync(PreCheckSettings s, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<PreCheckAnalysis> AnalyzeAsync(string samplePath, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<PreCheckAnalysis> AnalyzeSegmentsAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct) => AnalyzeSegmentsAsync(segments, s, threads, progress, null, ct);
        public Task<PreCheckAnalysis> AnalyzeSegmentsAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings s, int threads, Action<string> progress, string? excludeId, CancellationToken ct)
        { FromSegments++; SegmentsOnDisk = segments.All(x => File.Exists(x.Path)); return Task.FromResult(New()); }
        public Task<SpeechResult> SpeechAsync(string samplePath, PreCheckSettings s, int threads, CancellationToken ct) => Task.FromResult(new SpeechResult(null, false, 0, 0, 0, null));
        public Task<VectorsIdentity> VectorsIdentityAsync(PreCheckSettings s, CancellationToken ct) => Task.FromResult(id);
        public Task<PreCheckAnalysis> AnalyzeVectorsAsync(SegmentVectors v, PreCheckSettings s, int threads, Action<string> progress, string? excludeId, CancellationToken ct)
        { FromVectors++; Got = v; var a = New(); return Task.FromResult(a with { Seconds = new Dictionary<string, double> { ["vectorsFromNode"] = 1 } }); }
    }

    static PreCheckAnalysis New()
    {
        var w = PreCheck.Windows(6000, 300, S.WindowPositions);
        return new PreCheckAnalysis(null, 1, 60, 0, [], 0.1, new Dictionary<string, double>()) { Segments = w.Select(x => new PreCheckSegment(x.Position, x.Start, x.End, 30, new Dictionary<string, SegmentShare>())).ToList(), UploadGroups = new Dictionary<string, string?>(), GroupMembers = new Dictionary<string, IReadOnlyList<GroupCopy>>() };
    }

    static async Task PutSample(FakeStore s, string id, Func<IReadOnlyList<SampleSegment>, SampleVectorsOutput?>? vectors, double duration = 6000)
    {
        var w = PreCheck.Windows(duration, 300, S.WindowPositions);
        for (int k = 0; k < w.Count; k++) await s.PutAsync(P.Video(id, $"sample/sample{k}.mp4"), [1, 2, 3], null, null, false, default);
        await s.PutAsync(P.Video(id, "sample/audio.mka"), [1], null, null, false, default);
        await s.PutAsync(P.Video(id, "sample/info.json"), "{}"u8.ToArray(), null, null, false, default);
        if (vectors?.Invoke(w.Select(x => new SampleSegment("x", x.Start, x.End, x.Position)).ToList()) is { } o)
        {
            await s.PutAsync(P.Video(id, "sample/vectors.bin"), o.Bin, null, null, false, default);
            await s.PutAsync(P.Video(id, "sample/vectors.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(o.Meta), null, null, false, default);
        }
        var m = new JsonObject { ["v"] = 1, ["duration"] = duration, ["segments"] = new JsonArray(w.Select((x, k) => (JsonNode)new JsonObject { ["file"] = $"sample{k}.mp4", ["start"] = x.Start, ["end"] = x.End, ["position"] = x.Position }).ToArray()), ["audio"] = "audio.mka" };
        await s.PutAsync(P.Video(id, "sample/sample.json"), System.Text.Encoding.UTF8.GetBytes(m.ToJsonString()), null, null, false, default);
        await VideoJsonSeed.PutAsync(s, P, id, duration);
    }

    static SampleVectorsOutput Good(IReadOnlyList<SampleSegment> segs)
    {
        var v = new SegmentVectors(Rows(4), 4, segs.Select(x => new PreCheckAnalyzer.SegInfo(x.Position, x.Start, x.End, 2)).ToList(), [1, 2, 3, 4], null, new() { ["frames"] = 1.5, ["sscd"] = 2.5 });
        return SampleVectorsIo.Build(v, Id(), "9.9.9", "node-1", "2026-12-13T00:00:00Z");
    }

    static async Task<(PreCheckStage.Run? Run, VecAnalyzer An)> Check(Func<IReadOnlyList<SampleSegment>, SampleVectorsOutput?>? vectors, VectorsIdentity? serverId = null, Func<FakeStore, Task>? tamper = null, PreCheckSettings? settings = null)
    {
        var store = new FakeStore(); await PutSample(store, "chkvec0001", vectors); if (tamper != null) await tamper(store);
        var an = new VecAnalyzer(serverId ?? Id()); var pre = new PreCheckStage(new Tools(new HttpClient()), an, settings ?? new PreCheckSettings { AiRule = false }, "t");
        var ctx = new JobContext { Job = new JobDescriptor { JobId = "chkvec0001", Stage = "check" }, Stage = "check", Store = store, Paths = P, NodeId = "serve", Token = default, ThreadShare = () => 2, Report = (_, _) => { } };
        return (await pre.AnalyzeSampleAsync(ctx, null, default, strict: true), an);
    }

    [Fact]
    public async Task The_server_uses_the_vectors_when_the_models_match_and_fetches_no_segment()
    {
        var (run, an) = await Check(Good);
        Assert.NotNull(run); Assert.Equal((1, 0), (an.FromVectors, an.FromSegments));
        Assert.Equal(4, an.Got!.Count); Assert.Equal(Rows(4), an.Got.F16); Assert.Equal([1, 2, 3, 4], an.Got.Times); Assert.Equal("9.9.9", an.Got.NodeVersion); Assert.Equal(2, an.Got.Info.Count);
        Assert.Equal(1, (double)run!.Record["seconds"]!["vectorsFromNode"]!);
    }

    [Fact]
    public async Task A_missing_vectors_file_is_an_expected_miss_and_not_a_failed_store_op()
    {
        var fs = new FakeStore(); var meter = new StoreMeter(); var ms = new MeteredStore(fs, meter);
        var (v, why) = await SampleVectorsIo.TryLoadAsync(ms, P, "nofile00001", new JsonObject(), Id(), default);
        Assert.Null(v); Assert.Contains("older node", why);
        Assert.Equal(0, meter.TotalFailed);                     // listed as "get?404", never as a failure
        Assert.Contains("get?404", meter.TableText());
        using (StoreMeter.ExpectPresent()) await ms.GetAsync(P.Video("nofile00001", "sample/other.json"), default);
        Assert.Equal(1, meter.TotalFailed);                     // the same 404 outside the scope stays a failure (the test can fail)
    }

    [Fact]
    public async Task The_server_falls_back_when_the_file_is_missing_or_does_not_match()
    {
        var (_, none) = await Check(null); Assert.Equal((0, 1), (none.FromVectors, none.FromSegments)); Assert.True(none.SegmentsOnDisk);   // an old node: the segments are fetched and analysed as before
        var (_, model) = await Check(Good, serverId: Id("bb")); Assert.Equal((0, 1), (model.FromVectors, model.FromSegments));                   // another SSCD file
        var (_, frames) = await Check(Good, serverId: Id() with { Frames = 30 }); Assert.Equal((0, 1), (frames.FromVectors, frames.FromSegments));  // another frame setting
        var (_, pre) = await Check(Good, serverId: Id() with { Preprocess = "ffmpeg-v1" }); Assert.Equal((0, 1), (pre.FromVectors, pre.FromSegments));
        var (_, ff) = await Check(Good, serverId: Id() with { Ffmpeg = "ffmpeg version n8.0" }); Assert.Equal((0, 1), (ff.FromVectors, ff.FromSegments));   // another ffmpeg build than the node's
        var (_, probe) = await Check(Good, serverId: Id() with { AiFrames = "ai-frames-v9" }); Assert.Equal((0, 1), (probe.FromVectors, probe.FromSegments));
    }

    [Fact]
    public async Task The_server_falls_back_on_a_damaged_file_or_when_a_needed_face_result_is_missing()
    {
        var (_, cut) = await Check(Good, tamper: async st => { var n = P.Video("chkvec0001", "sample/vectors.bin"); await st.PutAsync(n, st[n].Data[..100], null, null, false, default); });
        Assert.Equal((0, 1), (cut.FromVectors, cut.FromSegments));
        var (_, flipped) = await Check(Good, tamper: async st => { var n = P.Video("chkvec0001", "sample/vectors.bin"); var d = st[n].Data.ToArray(); d[5] ^= 1; await st.PutAsync(n, d, null, null, false, default); });
        Assert.Equal((0, 1), (flipped.FromVectors, flipped.FromSegments));
        var (_, nobin) = await Check(Good, tamper: st => { st.Blobs.Remove(P.Video("chkvec0001", "sample/vectors.bin")); return Task.CompletedTask; });
        Assert.Equal((0, 1), (nobin.FromVectors, nobin.FromSegments));
        var (_, shifted) = await Check(segs => Good(segs.Select(x => new SampleSegment(x.Path, x.Start + 5, x.End + 5, x.Position)).ToList()));   // a re-sampled upload: the file is for other windows
        Assert.Equal((0, 1), (shifted.FromVectors, shifted.FromSegments));
        // the AI rule needs the face probe: a file without one is not used, with one it is
        var faceId = Id() with { Faces = AiFaceProbe.ModelId + "/buffalo_s", FacesSha = "cc" };
        var (_, noFace) = await Check(Good, serverId: faceId, settings: new PreCheckSettings { AiRule = true }); Assert.Equal((0, 1), (noFace.FromVectors, noFace.FromSegments));
        SampleVectorsOutput WithFace(IReadOnlyList<SampleSegment> segs)
        {
            var v = new SegmentVectors(Rows(4), 4, segs.Select(x => new PreCheckAnalyzer.SegInfo(x.Position, x.Start, x.End, 2)).ToList(), [1, 2, 3, 4], new AiFaceResult(0.31, 2, 20, [0.3, 0.32], AiFaceProbe.ModelId), []);
            return SampleVectorsIo.Build(v, faceId, "9.9.9", "node-1", "2026-12-13T00:00:00Z");
        }
        var (_, face) = await Check(WithFace, serverId: faceId, settings: new PreCheckSettings { AiRule = true });
        Assert.Equal((1, 0), (face.FromVectors, face.FromSegments)); Assert.Equal(0.31, face.Got!.Face!.Score); Assert.Equal([0.3, 0.32], face.Got.Face.PersonScores);
    }

    [Fact]
    public async Task The_service_names_the_path_in_its_step_split_and_counts_vectors_from_nodes()
    {
        var (run, _) = await Check(Good); var split = PreCheckServer.StepSplit(run!.Record["seconds"] as JsonObject);
        Assert.Equal(1, split["vectorsFromNode"]);
        var (run2, _) = await Check(null); Assert.Equal(0, PreCheckServer.StepSplit(run2!.Record["seconds"] as JsonObject)["vectorsFromNode"]);
    }

    // ------------------------------------------------------------------ parity on a synthetic fixture (real ffmpeg; the embedder is a deterministic stand-in for the model)
    [Fact]
    public async Task The_node_way_vectors_round_trip_to_exactly_what_the_server_would_embed_from_the_same_segments()
    {
        var tl = await RealFfmpeg(); if (tl is null) return;
        var root = Path.Combine(Path.GetTempPath(), "sv-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        try
        {
            var vid = Path.Combine(root, "v.mp4");
            var r = await Proc.RunAsync(tl.Value.Ff, ["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=5,format=yuv420p", "-t", "20", "-c:v", "mpeg4", "-q:v", "2", vid], default); Assert.True(r.ExitCode == 0, r.Stderr);
            var cfg = new NodeConfig(); var tools = new Tools(new HttpClient(), cfg); tools.UseFfmpeg(tl.Value.Ff, tl.Value.Probe);
            var emb = 0;   // a row per frame, a function of the frame's JPEG bytes
            PreCheckAnalyzer.Embedder embedder = (dir, n, box, th, pr, ct) => { Interlocked.Increment(ref emb); var b = new byte[n * Sscd.Dim * 2]; for (int i = 0; i < n; i++) { var j = File.ReadAllBytes(Path.Combine(dir, $"{i:D6}.jpg")); for (int d = 0; d < Sscd.Dim; d++) BitConverter.TryWriteBytes(b.AsSpan((i * Sscd.Dim + d) * 2, 2), (Half)((j[(d * 13) % j.Length] - 128) / 128f)); } return Task.FromResult(b); };
            var an = new PreCheckAnalyzer(tools, cfg, new HttpClient(), new FakeStore(), P, new SearchIndexCache(Path.Combine(root, "c"), TimeSpan.FromMinutes(1))) { SkipModelCheck = true, EmbedOverride = embedder, InProcess = true };
            var s = new PreCheckSettings { Frames = 8, AiRule = false };
            var segs = new List<SampleSegment> { new(vid, 0, 20, 0.3), new(vid, 100, 120, 0.7) };
            var node = await an.ComputeVectorsAsync(segs, s, 1, _ => { }, default);
            var again = await an.ComputeVectorsAsync(segs, s, 1, _ => { }, default);   // the server way is this same code: the same bytes
            Assert.Equal(8, node.Count); Assert.Equal(node.F16, again.F16); Assert.Equal(node.Times, again.Times); Assert.Equal([4, 4], node.Info.Select(x => x.Frames));
            var id = await an.VectorsIdentityAsync(s, default); Assert.Equal("override", id.Sscd);
            var o = SampleVectorsIo.Build(node, id, "t", "n", "2026-12-13T00:00:00Z");
            var store = new FakeStore(); await store.PutAsync(P.Video("fix0000001", "sample/vectors.bin"), o.Bin, null, null, false, default); await store.PutAsync(P.Video("fix0000001", "sample/vectors.json"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(o.Meta), null, null, false, default);
            var marker = new JsonObject { ["segments"] = new JsonArray(segs.Select(x => (JsonNode)new JsonObject { ["start"] = x.Start, ["end"] = x.End }).ToArray()) };
            var (v, why) = await SampleVectorsIo.TryLoadAsync(store, P, "fix0000001", marker, id, default);
            Assert.True(v != null, why); Assert.Equal(node.F16, v!.F16); Assert.Equal(node.Info, v.Info); Assert.Equal(8, v.Times.Count);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    static async Task<(string Ff, string Probe)?> RealFfmpeg()
    {
        async Task<string?> Find(string name)
        {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var f = Path.Combine(d, OperatingSystem.IsWindows() ? name + ".exe" : name);
                if (!File.Exists(f)) continue;
                try { var r = await Proc.RunAsync(f, ["-version"], default); if (r.ExitCode == 0 && r.Stdout.Contains(" version")) return f; } catch { }
            }
            return null;
        }
        var ff = await Find("ffmpeg"); var pr = await Find("ffprobe");
        return ff != null && pr != null ? (ff, pr) : null;
    }
}
