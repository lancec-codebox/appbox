using System.Text.Json.Nodes;
using IndexNode;
using Xunit;
using Xunit.Abstractions;
using static IndexNode.Tests.ActorsBuildTests;

namespace IndexNode.Tests;

/// <summary>2026-12-11: a clip-only claim near its floor. It was 75 store ops (a LIST that opened all nine stage zips, 11 HEADs for a virtual processed.json, a second video.json read, the clip output read back). Now: one raw LIST, frames.zip whole (the step), clip.json, video.json once, clipseg.json.</summary>
public class ClipOpsTests(ITestOutputHelper output)
{
    static readonly Paths P = new("index/");
    /// <summary>The ceiling of a clip-only claim whose work is already done or whose output is read, on the live wire (every request counted).</summary>
    const int CheckCeiling = 3;   // list, clip.json, the closing list

    static async Task<(FakeStore Fs, string Dir)> Upload(string id)
    {
        var raw = new FakeStore(); var fs = new FakeStore(); var dir = Path.Combine(Path.GetTempPath(), "clipops-" + Guid.NewGuid().ToString("N")[..6]);
        await Drama(raw, id, Unit((0, 1)), (200, 150, 100), n: 16, seed: 4);
        var put = new StageZipStore(fs, Path.Combine(dir, "put"));
        foreach (var b in await raw.ListAsync(P.VideoDir(id), false, false, default)) await put.PutAsync(b.Name, (await raw.GetAsync(b.Name, default))!.Data, null, null, false, default);
        foreach (var (z, f) in new[] { ("sscd", "sscd/manifest.json"), ("centers", "centers/manifest.json"), ("thumbs", "thumbs/manifest.json"), ("transcribe", "asr/a.json"), ("ocrsubs", "ocr/lines.json"), ("describe", "describe.json"), ("translate", "subs/ai/x.json"), ("comments", "comments/c.json"), ("download", "info.json") })
            await put.PutAsync(P.Video(id, f), [1, 2, 3], null, null, false, default);
        foreach (var st in new[] { "download", "frames", "sscd", "centers", "thumbs", "transcribe", "ocrsubs", "cast", "describe", "translate", "comments" }) await put.CommitStageAsync(id, st, "n1", false, false, default);
        await fs.PutAsync(P.Video(id, "video.mp4"), [1, 2], null, null, false, default);
        await VideoJson.UpdateAsync(fs, P, id, r => { r["duration"] = 60; r["grouping"] = new JsonObject { ["v"] = 1, ["proposal"] = new JsonObject { ["kind"] = "new", ["mixed"] = false }, ["seq"] = 1, ["frames"] = 16 }; }, default);
        return (fs, dir);
    }

    static JobContext Ctx(IStore store, string id) => new()
    {
        Job = JobDescriptor.NewStep("clip", id), Stage = "clip", BlobName = "", LeaseId = "", Worker = 0, Store = store, Paths = P, NodeId = "n-1", Token = default, ThreadShare = () => 2, Report = (_, _) => { },
    };

    [Fact]
    public async Task A_clip_only_claim_that_finds_its_output_current_opens_no_stage_zip_and_reads_no_virtual_processed_json()
    {
        const string id = "cOps"; var (fs, dir) = await Upload(id);
        try
        {
            // the clip output is current: the claim only has to find that out
            var frames = Enumerable.Range(0, 16).Select(i => new ClipFrame(i, 0, (uint)i, 10, (uint)i)).ToList();
            await ClipOutput.WriteAsync(fs, P, id, frames, new byte[16 * Clip.Dim * 2], default);
            var m = new StoreMeter { Limits = new StorageLimits { MaxPerStep = 1000, MaxPerMin = 100000, WarnPerMin = 100000, MaxFailuresPerMin = 100000 } };
            var rest = FakeBlobHttp.Rest(fs, m, out var http); var store = StageZipStore.Wrap(rest, Path.Combine(dir, "run"));
            m.Reset(); while (http.Log.TryDequeue(out _)) { }
            using (m.BeginStep(1000, null)) await new ProcessStage(new Tools(new HttpClient()), store, new NodeConfig(), new HttpClient()).RunAsync(Ctx(store, id));
            output.WriteLine("clip-only claim, output current: " + m.Total + " ops = " + string.Join(" | ", http.Log));
            Assert.DoesNotContain(http.Log, l => l.Contains(".zip"));   // not one stage zip was touched (no GET, HEAD, tags or range)
            Assert.DoesNotContain(http.Log, l => l.Contains("video.json"));   // the duration is only for a step that decodes the video
            Assert.True(m.Total <= CheckCeiling, m.Total + " ops: " + string.Join(" | ", http.Log));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task ClipSync_with_the_output_just_written_does_not_read_it_back()
    {
        const string id = "cSync"; var (fs, dir) = await Upload(id);
        try
        {
            var frames = Enumerable.Range(0, 16).Select(i => new ClipFrame(i, 0, (uint)i, 10, (uint)i)).ToList(); var f16 = new byte[16 * Clip.Dim * 2];
            var store = new OpCountingStore(fs, false);
            await ClipOutput.WriteAsync(store, P, id, frames, f16, default);
            var o = await ClipSync.SyncAsync(store, P, id, default, known: (f16, ClipOutput.Numbered(frames)));
            var ops = store.Ops; output.WriteLine("ClipSync with known output: " + store.Reads + " reads, " + store.Writes + " writes = " + string.Join(", ", ops.Select(kv => kv.Key + " " + kv.Value)) + "; " + o.State);
            Assert.Equal("written", o.State);
            // the read-backs of clip.json, clip.f16 and clip.table are gone: reads are video.json, the marker, and the segment writer's own placement (2 lists, 4 block lists for the two kinds)
            Assert.Equal(2, ops["GetAsync"]); Assert.Equal(0, ops.GetValueOrDefault("GetRangeAsync"));
            Assert.True(store.Reads <= 8 && store.Writes <= 8, store.Reads + " reads, " + store.Writes + " writes: " + string.Join(", ", ops.Select(kv => kv.Key + " " + kv.Value)));
            var o2 = await ClipSync.SyncAsync(store, P, id, default);   // the same answer as with the read-back
            Assert.Equal("unchanged", o2.State);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("row", 0)]        // the table row's s_grouping answers: no video.json read
    [InlineData("inblob", 1)]     // grouping kept in the blob: video.json is read
    [InlineData("norow", 1)]      // no row yet: video.json is read
    public async Task ClipSync_reads_grouping_from_the_table_row_not_video_json(string mode, int blobGets)
    {
        string id = "g" + mode; var (fs, dir) = await Upload(id);
        try
        {
            var frames = Enumerable.Range(0, 16).Select(i => new ClipFrame(i, 0, (uint)i, 10, (uint)i)).ToList(); var f16 = new byte[16 * Clip.Dim * 2];
            var store = new OpCountingStore(fs, false); var t = new FakeMediaTable(); MediaTables.Attach(store, t); MediaTables.SetReads(store, true);
            var grouping = (await VideoJson.ReadBlobAsync(fs, P, id, default, true))!.Root["grouping"]!.DeepClone();
            if (mode != "norow") await t.MergeAsync(MediaTables.Upload, id, new System.Text.Json.Nodes.JsonObject { [MediaRecords.Prop("grouping")] = grouping.ToJsonString(), [MediaRecords.InBlob] = mode == "inblob" ? "grouping" : null }, default);
            VideoJson.ClearCache(store);
            await ClipOutput.WriteAsync(store, P, id, frames, f16, default);
            int before = t.Gets; var rec = await ClipSync.ReadGroupingAsync(store, P, id, default);
            Assert.NotNull(rec); Assert.Equal(mode == "row" ? 1 : 2, t.Gets - before);   // the select point read, plus VideoJson's own row read on the fallbacks
            var o = await ClipSync.SyncAsync(store, P, id, default, known: (f16, ClipOutput.Numbered(frames)));
            output.WriteLine(mode + ": " + o.State + "; table gets " + t.Gets + "; ops " + string.Join(", ", store.Ops.Select(kv => kv.Key + " " + kv.Value)));
            Assert.Equal("written", o.State);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task The_four_clip_outputs_are_one_Put_Blob_each_with_no_head_tags_or_hydrate()
    {
        var fs = new FakeStore(); var rest = FakeBlobHttp.Rest(fs, new StoreMeter(), out var http);
        var frames = Enumerable.Range(0, 16).Select(i => new ClipFrame(i, 0, (uint)i, 10, (uint)i)).ToList(); var f16 = new byte[16 * Clip.Dim * 2];
        const string id = "wOnly";
        await ClipOutput.WriteAsync(rest, P, id, frames, f16, default);
        var m = new ClipMarker(Clip.ModelId, ClipCodes.Scheme, Clip.Dim, 16, "c", "v", "b", 1, Clip.Preprocessing);
        await rest.PutAsync(P.Video(id, ClipMarker.File), m.ToJson(), null, null, false, default, "application/json");
        var log = http.Log.ToList(); output.WriteLine(string.Join(" | ", log));
        Assert.Equal(4, log.Count); Assert.All(log, l => Assert.StartsWith("PUT ", l)); Assert.DoesNotContain(log, l => l.Contains('?'));   // no tags, metadata, block or head call: a Put Blob replaces the blob, its ghost tags and metadata with it (no x-ms-tags sent)
    }
}
