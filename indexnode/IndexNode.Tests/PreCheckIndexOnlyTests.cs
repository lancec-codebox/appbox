using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>Owner 2026-12-09 ~9:40 PM PT: processing's precheck compares against the published search index ONLY (no fresh reads of other uploads); an index newer than the verdict still triggers the re-check.</summary>
public class PreCheckIndexOnlyTests
{
    static readonly Paths P = new("index-test/");

    sealed class RuleAnalyzer(DateTimeOffset? built) : IPreCheckAnalyzer
    {
        public int Attempts;   // UnavailableAsync is the first analyzer call of a re-check; it answers "unavailable" so nothing else runs
        public Task<string?> UnavailableAsync(PreCheckSettings s, CancellationToken ct) { Interlocked.Increment(ref Attempts); return Task.FromResult<string?>("test: stop here"); }
        public Task<DateTimeOffset?> IndexBuiltAtAsync(CancellationToken ct) => Task.FromResult(built);
        public Task<PreCheckAnalysis> AnalyzeAsync(string samplePath, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<PreCheckAnalysis> AnalyzeSegmentsAsync(IReadOnlyList<SampleSegment> segments, PreCheckSettings s, int threads, Action<string> progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<SpeechResult> SpeechAsync(string samplePath, PreCheckSettings s, int threads, CancellationToken ct) => throw new NotSupportedException();
    }

    static async Task<int> AttemptsAsync(string verdictAt, DateTimeOffset? built)
    {
        var fs = new FakeStore(); const string id = "rule0000001";
        await VideoJsonSeed.PutAsync(fs, P, id, 1800, precheck: new JsonObject { ["decision"] = "new", ["at"] = verdictAt });
        await fs.PutAsync(P.Video(id, "video.mp4"), [1], null, null, false, default);
        var an = new RuleAnalyzer(built);
        var job = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + id, 480, null); job.JobId = id;
        await new PreCheckStage(new Tools(new HttpClient(), new NodeConfig()), an, new PreCheckSettings(), "t")
            .RunAsync(new JobContext { Job = job, Stage = "process", Store = fs, Paths = P, NodeId = "t", Token = default, ThreadShare = () => 1, Report = (_, _) => { } });
        return an.Attempts;
    }

    [Fact]
    public async Task An_index_newer_than_the_verdict_triggers_the_recheck() =>
        Assert.Equal(1, await AttemptsAsync("2026-12-01T00:00:00Z", DateTimeOffset.Parse("2026-12-09T00:00:00Z")));

    [Fact]
    public async Task A_verdict_newer_than_the_index_is_not_rechecked() =>
        Assert.Equal(0, await AttemptsAsync("2026-12-09T12:00:00Z", DateTimeOffset.Parse("2026-12-09T00:00:00Z")));

    [Fact]
    public void The_node_precheck_has_no_fresh_lookup()
    {
        var cfg = new NodeConfig();
        var an = Commands.MakeNodePreCheck(new Tools(new HttpClient(), cfg), cfg, new HttpClient(), new FakeStore(), P);
        Assert.Null(Assert.IsType<PreCheckAnalyzer>(an).FreshUploads);   // no reads of other uploads' frames or codes: the published index only
    }

    [Fact]
    public void The_check_server_node_name_is_what_it_wrote_before_and_maps_to_sample()
    {
        Assert.Equal("precheck-service", MediaRecords.CheckServerNode);   // the text PreCheckService.cs wrote before 0.13.177
        Assert.Equal(MediaRecords.Sample, MediaRecords.CaughtBy(null, MediaRecords.CheckServerNode));
        Assert.Equal(MediaRecords.Sample, MediaRecords.CaughtBy(null, "serve"));   // the check server's stage context (NodeId "serve")
        Assert.Equal(MediaRecords.Preprocess, MediaRecords.CaughtBy(null, "t4-1"));
        Assert.Equal(MediaRecords.Preprocess, MediaRecords.CaughtBy("stored-video", "serve"));   // the record's source wins
    }
}
