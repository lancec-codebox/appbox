using System.Net;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>0.13.190: describe write mode: the version check before any model call, one write plan with import, paced writes, rows after blobs.</summary>
public class DescribeWriteTests
{
    static string G(string n) => Path.Combine(AppContext.BaseDirectory, "Describe", "golden", n);
    sealed class Boom : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) { Calls++; throw new HttpRequestException("model down"); }
    }
    static JobContext Ctx(FakeStore s, string id) => new() { Job = JobDescriptor.NewStep("describe", id), Stage = "describe", BlobName = id, Store = s, Paths = new Paths("index/"), NodeId = "n", Token = default, ThreadShare = () => 1, Report = (_, _) => { } };

    [Fact]
    public async Task Current_ComparesVersionAndSource()
    {
        var t = new FakeMediaTable();
        await t.MergeAsync(Entry.DramaPartition, "d1", new JsonObject { ["entryVersion"] = Entry.EntryVersion, ["entrySource"] = Entry.ExpectedDramaSource() }, default);
        var row = await t.GetAsync(Entry.DramaPartition, "d1", Entry.VersionFields, default);
        Assert.True(DescribeImport.Current(row, Entry.EntryVersion, Entry.ExpectedDramaSource()));
        Assert.False(DescribeImport.Current(row, Entry.EntryVersion, "other"));
        Assert.False(DescribeImport.Current(row, Entry.EntryVersion - 1, Entry.ExpectedDramaSource()));
        Assert.False(DescribeImport.Current(null, Entry.EntryVersion, Entry.ExpectedDramaSource()));
    }

    [Fact]
    public async Task Stage_SkipsBeforeAnyModelCall_WhenTheDramaRowIsCurrent()
    {
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t);
        await s.PutAsync("index/search/head.yaml", System.Text.Encoding.UTF8.GetBytes("version: 1\n"), null, null, false, default);
        await GroupStore.WriteAsync(s, new Paths("index/"), new GroupSet(), 1, default);
        await t.MergeAsync(Entry.DramaPartition, "u1", new JsonObject { ["entryVersion"] = Entry.EntryVersion, ["entrySource"] = Entry.ExpectedDramaSource() }, default);
        var h = new Boom();
        var st = new DescribeStage(new HttpClient(h), new DescribeRunConfig(), DescribeRules.Load(G("rules.json")), Directory.CreateTempSubdirectory("dw").FullName);
        var ctx = Ctx(s, "u1");
        await st.RunAsync(ctx);
        Assert.Equal(0, h.Calls); Assert.Null(ctx.NextDue); Assert.Equal(StepVersions.DescribeWindowed, ctx.StepVersion);
        Assert.DoesNotContain(s.Names("index/"), n => n.Contains("/entry/"));
    }

    [Fact]
    public async Task Write_PacesEveryWrite_RowsAfterBlobs()
    {
        var s = new FakeStore(); var t = new FakeMediaTable();
        var blobs = new Dictionary<string, byte[]> { ["entry/a.json"] = [1], ["entry/b.json"] = [2] };
        var plan = new Entry.PlanV3(new Entry.Plan("u1", new JsonObject { ["entryVersion"] = 4 }, blobs, []), "d1", new JsonObject { ["describedUpload"] = "u1" }, []);
        int paced = 0; var tablesAtPace = new List<int>();
        var ops = await Entry.WriteV3CountedAsync(s, new Paths("index/"), t, plan, default, _ => { paced++; tablesAtPace.Add(t.Requests); return Task.CompletedTask; });
        Assert.Equal(4, paced);                          // 2 blobs, upload row, drama row
        Assert.Equal(new[] { 0, 0, 0, 1 }, tablesAtPace); // blobs first, then the upload row, the drama row last
        Assert.Equal(4, ops.Total);
    }
}
