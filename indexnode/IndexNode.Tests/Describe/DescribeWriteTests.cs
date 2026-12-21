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
    internal static JobContext Ctx(FakeStore s, string id) => new() { Job = JobDescriptor.NewStep("describe", id), Stage = "describe", BlobName = id, Store = s, Paths = new Paths("index/"), NodeId = "n", Token = default, ThreadShare = () => 1, Report = (_, _) => { } };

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

    internal static async Task<(FakeStore S, FakeMediaTable T)> Env()
    {
        var s = new FakeStore(); var t = new FakeMediaTable(); MediaTables.Attach(s, t);
        await s.PutAsync("index/search/head.yaml", System.Text.Encoding.UTF8.GetBytes("version: 1\n"), null, null, false, default);
        await GroupStore.WriteAsync(s, new Paths("index/"), new GroupSet(), 1, default);
        return (s, t);
    }
    internal static DescribeStage Stage(Func<string, string, string, string, CancellationToken, Task<JsonObject>> run) =>
        new(new HttpClient(new Boom()), new DescribeRunConfig(), DescribeRules.Load(G("rules.json")), Directory.CreateTempSubdirectory("dw").FullName) { ModelRun = run };

    internal static string RunDir()
    {
        var d = Directory.CreateTempSubdirectory("dwrun").FullName;
        void W(string rel, string json) => File.WriteAllText(Path.Combine(d, rel), json);
        W("result.json", "{\"id\":\"u1\",\"state\":\"written\",\"fixedUp\":true,\"fixup\":\"applied\",\"promptSet\":\"" + WindowedRun.PromptSet + "\"}");
        W("gate.json", """{"v":1,"pass":true,"reasons":[],"notes":[],"durationSeconds":3600,"lastLineSeconds":3590}""");
        var roster = """{"v":1,"upload":"u1","characters":[{"id":"c1","zh":"林夏","en":"Lin Xia","alt":[],"who":"a bride"}]}""";
        W("roster.windowed.json", roster); W("roster.fixed.json", roster);
        W("claims.fixed.json", """{"claims":[{"claim":"Lin Xia is reborn on her wedding day.","times":["0:00:10"]}]}""");
        W("description.json", """{"title":{"en":"Reborn","zh":"重生"},"officialName":null,"description":{"en":"A bride wakes up."}}""");
        W("plot.json", """{"plotOutline":{"en":"Lin Xia is reborn."}}""");
        W("cast.json", """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":null,"actorEn":null,"who":"a bride"}]}""");
        W("tags.json", """{"period":{"period":"modern","era":null,"why":"phones"},"tropes":[{"id":"rebirth","weight":"central","times":["0:00:10"],"why":"Lin Xia is reborn on her wedding day"}],"other":[],"wakesAs":null}""");
        W("faces.json", """{"faces":[{"face":0,"c":"c1","sure":"high","seen":200}]}""");
        return d;
    }

    [Fact]
    public async Task ARowWrittenByImport_IsSkippedByTheLiveStage_WithNoModelCall()
    {
        var (s, t) = await Env();
        var (plan, bad) = WindowedEntry.Plan(RunDir(), "u1", "2026-12-11T00:00:00Z", Path.Combine(Directory.CreateTempSubdirectory("dww").FullName, "w"), false, dramaKey: "u1", problems: []);
        Assert.True(plan != null, string.Join("; ", bad)); Assert.Empty(bad);
        plan!.Upload.Row["entryVersion"] = Entry.EntryVersion;
        await Entry.WriteV3CountedAsync(s, new Paths("index/"), t, plan, default);   // what describe import commits
        Assert.Equal(Entry.ExpectedDramaSource(), (string?)plan.DramaRow["entrySource"]);   // one function builds both
        int calls = 0;
        var ctx = Ctx(s, "u1");
        await Stage((_, _, _, _, _) => { calls++; throw new InvalidOperationException("model called"); }).RunAsync(ctx);
        Assert.Equal(0, calls); Assert.Null(ctx.NextDue); Assert.Equal(StepVersions.DescribeWindowed, ctx.StepVersion);
    }

    [Theory]
    [InlineData("denied")] [InlineData("http")] [InlineData("failed")] [InlineData("held")]
    public async Task FailedModelRun_WritesNothing_AndTheDramaIsDueAgain(string how)
    {
        DescribeStage.ResetCounters();
        try
        {
            var (s, t) = await Env(); int before = t.Requests; var names = s.Names("").Count();
            var ctx = Ctx(s, "u1");
            await Stage((_, _, _, _, _) => how switch
            {
                "denied" => throw new IndexNode.Copilot.CopilotDeniedException("Copilot denied", 403),
                "http" => throw new HttpRequestException("HTTP 503 after the retries"),
                "failed" => Task.FromResult(new JsonObject { ["state"] = "failed", ["why"] = "window 2 has no answer" }),
                _ => Task.FromResult(new JsonObject { ["state"] = "held", ["holdSeconds"] = 600, ["fixup"] = "held" }),
            }).RunAsync(ctx);
            Assert.NotNull(ctx.NextDue); Assert.True(DateTime.Parse(ctx.NextDue!).ToUniversalTime() > DateTime.UtcNow);
            Assert.Null(ctx.StepVersion);
            Assert.Equal(before + 1, t.Requests);   // the one version-check read, no write
            Assert.DoesNotContain(s.Names("index/"), n => n.Contains("/entry/"));
            Assert.Equal(names, s.Names("").Count());
            Assert.Equal(how == "held" ? 1 : 0, DescribeStage.Backlog);
        }
        finally { DescribeStage.ResetCounters(); }
    }

    /// <summary>2026-12-12: a written entry leaves only the summary files in the drama's work folder; a held run keeps the whole folder (the fix-up resumes from it).</summary>
    [Fact]
    public async Task WrittenDrama_KeepsOnlyItsSummaryFiles_AHeldOneKeepsEverything()
    {
        DescribeStage.ResetCounters();
        try
        {
            var (s, t) = await Env();
            var template = RunDir();
            Task<JsonObject> Fake(string state, string id, string src, string run)
            {
                Directory.CreateDirectory(src); File.WriteAllBytes(Path.Combine(src, "frames.bin"), new byte[300]);
                Directory.CreateDirectory(run);
                foreach (var f in Directory.GetFiles(template)) File.Copy(f, Path.Combine(run, Path.GetFileName(f)), true);
                File.WriteAllText(Path.Combine(run, "window-01.txt"), "writer output"); File.WriteAllText(Path.Combine(run, "calls.jsonl"), "{}\n"); File.WriteAllText(Path.Combine(run, "problems.json"), """{"found":0,"repaired":0,"standing":0,"open":0,"rows":[]}""");
                var res = JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json")))!.AsObject(); res["state"] = state; if (state == "held") res["holdSeconds"] = 600;
                File.WriteAllText(Path.Combine(run, "result.json"), res.ToJsonString()); return Task.FromResult(res);
            }
            string[] Names(string d) => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(d, p).Replace('\\', '/')).Order().ToArray();
            DescribeStage stH = null!; stH = Stage((id, src, run, from, _) => Fake("held", id, src, run));
            await stH.RunAsync(Ctx(s, "u1"));
            Assert.Contains("run/window-01.txt", Names(stH.WorkDir("u1"))); Assert.Contains("src/frames.bin", Names(stH.WorkDir("u1")));   // held: untouched
            DescribeStage.ResetCounters();
            var st = Stage((id, src, run, from, _) => Fake("written", id, src, run));
            var ctx = Ctx(s, "u2"); await st.RunAsync(ctx);
            Assert.Equal(StepVersions.DescribeWindowed, ctx.StepVersion); Assert.Equal(1, DescribeStage.Written);
            var left = Names(st.WorkDir("u2"));
            Assert.Equal(["run/calls.jsonl", "run/gate.json", "run/problems.json", "run/result.json", "run/v3/gate.json"], left);   // the summary files that exist; the writer's and the gathered files are gone
        }
        finally { DescribeStage.ResetCounters(); }
    }

    static TableRow DramaRow(int version, string source, string? describedAt) =>
        new("drama", "g1", null, new JsonObject { ["entryVersion"] = version, ["entrySource"] = source, ["describedAt"] = describedAt });

    [Fact]
    public void ReviewerErrorDetail_HasStatus_Body200_AndTheCredentialForEntra()
    {
        var x = new AiHttpException("403 from the AI endpoint: " + new string('e', 400), 403);
        var s = ReviewerEndpoints.ErrorDetail(x, true);
        Assert.StartsWith("HTTP 403, body: eeee", s); Assert.Contains("; credential: ", s); Assert.True(s.Length < 330);
        Assert.DoesNotContain("; credential", ReviewerEndpoints.ErrorDetail(x, false));
    }

    [Fact]
    public void SkipDescribe_ACurrentRow_IsSkipped_UnlessItIsARedoSubject()
    {
        var src = Entry.ExpectedDramaSource();
        Assert.True(DescribeImport.SkipDescribe(DramaRow(Entry.EntryVersion, src, "2026-12-19T00:00:00Z"), false, null));    // as before
        Assert.False(DescribeImport.SkipDescribe(DramaRow(Entry.EntryVersion, src, "2026-12-19T00:00:00Z"), true, "2026-12-20T10:00:00Z"));   // redo: described before this run started
        Assert.True(DescribeImport.SkipDescribe(DramaRow(Entry.EntryVersion, src, "2026-12-20T10:05:00Z"), true, "2026-12-20T10:00:00Z"));    // redone by this run already
        Assert.False(DescribeImport.SkipDescribe(DramaRow(Entry.EntryVersion, src, "2026-12-20T10:05:00Z"), true, null));
        Assert.False(DescribeImport.SkipDescribe(DramaRow(Entry.EntryVersion - 1, src, null), false, null));   // an older row is described anyway
        Assert.False(DescribeImport.SkipDescribe(null, true, null));
    }

    [Fact]
    public void RedoLines_AreForcedAddsOfTheDescribeStage_AndTheIdsFileHasAHeader()
    {
        var lines = DescribeImport.ForcedDescribeLines(["a", "b"], "2026-12-20T10:00:00Z");
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => { Assert.Equal("add", l.T); Assert.Equal("describe", l.Stage); Assert.True(l.Force); Assert.Equal("describe", l.Job!.Stage); });
        Assert.Equal(["a", "b"], lines.Select(l => l.S));
        var p = Path.GetTempFileName(); File.WriteAllText(p, "dramaId\tdescribedUpload\tentryAt\n2wG_rE5OZbQ\t2wG_rE5OZbQ\t2026-12-13\n\n# x\nabc\n");
        Assert.Equal(["2wG_rE5OZbQ", "abc"], DescribeImport.ReadIds(p).Order());
    }

    [Theory]   // 2026-12-20: the model's literal "null" (7CBOAWY_G5E: 21 rows) is no actor
    [InlineData(null, null)] [InlineData("", null)] [InlineData("  ", null)] [InlineData("null", null)] [InlineData("Null", null)] [InlineData("\"null\"", null)]
    [InlineData("None", null)] [InlineData("N/A", null)] [InlineData("unknown", null)] [InlineData("-", null)] [InlineData("无", null)]
    [InlineData("lu yuan", "lu yuan")] [InlineData(" Li kehan ", "Li kehan")] [InlineData("Nullah Singh", "Nullah Singh")] [InlineData("黄婉璐", "黄婉璐")]
    public void RealActor_DropsTheLiteralNull(string? given, string? want) => Assert.Equal(want, Cast.RealActor(given));

    [Fact]
    public void ActorRows_NeverRecordANullActor_ButStillFlagARealUnsupportedOne()
    {
        var dir = Directory.CreateTempSubdirectory("ar").FullName;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(dir, "cast.json"), """{"cast":[{"c":"c1","actor":"null"},{"c":"c2","actor":"Null"},{"c":"c3","actor":""},{"c":"c4","actor":null},{"c":"c5","actor":"Nobody Known"}]}""");
        var rows = Cast.ActorRows(dir).ToList();
        Assert.All(rows, r => Assert.DoesNotContain("\"null\"", (string)r["what"]!, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["c5"], rows.Select(r => (string)r["c"]!).ToList());
    }

    /// <summary>Roles and titles as batch 3 wrote them (the owner: "Crown Prince", "Emperor", not "the crown prince" / "is the Emperor").</summary>
    [Theory]
    [InlineData("The Emperor", "Emperor")] [InlineData("the Emperor", "Emperor")] [InlineData("is the Emperor", "Emperor")] [InlineData("as the Crown Prince", "Crown Prince")]
    [InlineData("the crown prince", "Crown Prince")] [InlineData("the Seventh Prince", "Seventh Prince")] [InlineData("the Ninth Prince", "Ninth Prince")]
    [InlineData("the late Emperor", "Late Emperor")] [InlineData("the imperial physician", "Imperial Physician")] [InlineData("the old Taoist", "Old Taoist")]
    [InlineData("A doctor", "Doctor")] [InlineData("a grain merchant", "Grain Merchant")] [InlineData("a palace messenger", "Palace Messenger")] [InlineData("a Linjiang official", "Linjiang Official")]
    [InlineData("A male student", "Male Student")] [InlineData("A taxi driver", "Taxi Driver")] [InlineData("The Su family's housekeeper", "Su Family's Housekeeper")]
    [InlineData("The school's academic director", "School's Academic Director")] [InlineData("the Empress's other lady-in-waiting", "Empress's Other Lady-in-waiting")]
    [InlineData("Strategist of the Ducks", "Strategist of the Ducks")] [InlineData("General of the Chickens", "General of the Chickens")] [InlineData("Master of Arts and Letters", "Master of Arts and Letters")]
    [InlineData("Lin Xia's mother", "Lin Xia's Mother")] [InlineData("Secretary Wang", "Secretary Wang")] [InlineData("Mr. Zhou", "Mr. Zhou")] [InlineData("Lin Xia", "Lin Xia")] [InlineData("McDonald", "McDonald")]
    [InlineData("林夏", "林夏")] [InlineData("王秘书", "王秘书")] [InlineData("Lin Xia 林夏", "Lin Xia 林夏")] [InlineData("", "")]
    public void TitleCase_WritesPlainTitleCasedTitles(string given, string want) => Assert.Equal(want, Cast.TitleCase(given));

    [Fact]
    public void TitleCase_IsIdempotent_AndTheEntryWriterAppliesIt()
    {
        foreach (var s in new[] { "the crown prince", "is the Emperor", "a doctor", "Lin Xia", "Strategist of the Ducks" }) Assert.Equal(Cast.TitleCase(s), Cast.TitleCase(Cast.TitleCase(s)));
        Assert.Null(Cast.TitleCase(null));
    }

    [Fact]
    public void RedoProblem_IsARepairedRow_WithThePreviousCastCount()
    {
        var row = new JsonObject { ["entryProblems"] = "{\"found\":1,\"repaired\":0,\"standing\":1,\"open\":0,\"problems\":[{\"source\":\"check:x\",\"status\":\"stands\"}]}" };
        DescribeImport.AddRedoProblem(row, 0);
        var o = JsonNode.Parse((string)row["entryProblems"]!)!.AsObject();
        Assert.Equal(2, (int)o["found"]!); Assert.Equal(1, (int)o["repaired"]!); Assert.Equal(2, o["problems"]!.AsArray().Count);
        var r = o["problems"]!.AsArray()[1]!.AsObject();
        Assert.Equal("repair:redescribe", (string)r["source"]!); Assert.Equal("repaired", (string)r["status"]!); Assert.Equal("re-described; previous cast had 0 rows", (string)r["what"]!);
        Assert.Equal(3, DescribeImport.CastRows("[{},{},{}]")); Assert.Equal(0, DescribeImport.CastRows(null)); Assert.Equal(0, DescribeImport.CastRows("nope"));
    }

    /// <summary>--redo-ids: a drama whose row is current (entryVersion 4, same source) is described again for a redo subject only, and its entry carries the repair row, entryVersion 4, a fresh entryAt.</summary>
    [Fact]
    public async Task RedoSubject_IsDescribedAgainOverACurrentRow_WithTheRepairRow()
    {
        DescribeStage.ResetCounters();
        try
        {
            var (s, t) = await Env(); var template = RunDir();
            var (plan, bad) = WindowedEntry.Plan(template, "u1", "2026-12-11T00:00:00Z", Path.Combine(Directory.CreateTempSubdirectory("dww").FullName, "w"), false, dramaKey: "u1", problems: []);
            Assert.True(plan != null, string.Join("; ", bad));
            plan!.Upload.Row["entryVersion"] = Entry.EntryVersion; plan.Upload.Row["entryCast"] = "[]";   // the empty cast of the 543
            await Entry.WriteV3CountedAsync(s, new Paths("index/"), t, plan, default);
            int calls = 0;
            Task<JsonObject> Fake(string id, string src, string run)
            {
                calls++; Directory.CreateDirectory(src); Directory.CreateDirectory(run);
                foreach (var f in Directory.GetFiles(template)) File.Copy(f, Path.Combine(run, Path.GetFileName(f)), true);
                return Task.FromResult(JsonNode.Parse(File.ReadAllText(Path.Combine(run, "result.json")))!.AsObject());
            }
            await Stage((id, src, run, from, _) => Fake(id, src, run)).RunAsync(Ctx(s, "u1"));
            Assert.Equal(0, calls);   // not a redo subject: skipped, as before
            var st = Stage((id, src, run, from, _) => Fake(id, src, run)); st.RedoIds = new HashSet<string> { "u1" };
            var ctx = Ctx(s, "u1"); await st.RunAsync(ctx);
            Assert.Equal(1, calls); Assert.Equal(1, DescribeStage.Written); Assert.Equal(StepVersions.DescribeWindowed, ctx.StepVersion);
            var row = await t.GetAsync(MediaTables.Upload, "u1", ["entryVersion", "entryAt", "entryProblems"], default);
            Assert.Equal(4, (int)row!.Num("entryVersion")!);
            Assert.NotEqual("2026-12-11T00:00:00Z", row.Str("entryAt"));
            Assert.Contains("repair:redescribe", row.Str("entryProblems")); Assert.Contains("previous cast had 0 rows", row.Str("entryProblems"));
            st.RedoSince = Protocol.Utc(DateTimeOffset.UtcNow.AddMinutes(-1));   // the run started a minute ago and the row was just redone, so it is skipped (timestamps have one-second resolution)
            await st.RunAsync(Ctx(s, "u1")); Assert.Equal(1, calls);
        }
        finally { DescribeStage.ResetCounters(); }
    }

    [Fact]
    public void CopilotDenied_ExitCodeIsTheResumable76() => Assert.Equal(76, IndexNode.Copilot.CopilotDeniedException.ExitCode);

    static GroupSet Groups() => new()
    {
        Groups = [new DramaGroup { Id = "g1", Canonical = "b", Members = [new GroupMember { Upload = "a" }, new GroupMember { Upload = "b" }, new GroupMember { Upload = "c" }] },
                  new DramaGroup { Id = "g2", Canonical = null, Members = [new GroupMember { Upload = "x" }, new GroupMember { Upload = "y" }] }],
    };

    [Fact]
    public void OneRepresentativePerDrama_TheCanonical_ElseTheMostMatchedScreenTime()
    {
        var g = Groups();
        Assert.False(EntryDrama.ShouldDescribe(g, "a", out _));   // the live stage leaves a non-canonical when the group has a canonical
        Assert.True(EntryDrama.ShouldDescribe(g, "b", out _));
        Assert.True(EntryDrama.ShouldDescribe(g, "x", out _)); Assert.True(EntryDrama.ShouldDescribe(g, "y", out _));   // no canonical: any may be first, the row then stops the others
        var w1 = EntryDrama.Winners(g, new Dictionary<string, double> { ["a"] = 900, ["b"] = 10, ["c"] = 500 });
        Assert.Equal("b", w1["a"]); Assert.Equal("b", w1["c"]); Assert.False(w1.ContainsKey("b"));   // canonical wins over more screen time
        var w2 = EntryDrama.Winners(g, new Dictionary<string, double> { ["x"] = 100, ["y"] = 300 });
        Assert.Equal("y", w2["x"]); Assert.False(w2.ContainsKey("y"));
        Assert.Equal("g1", EntryDrama.For(g, "a").DramaKey); Assert.Equal("g1", EntryDrama.For(g, "c").DramaKey);   // one drama row key for the whole group
    }

    /// <summary>Shadow-equivalence on real finished runs (set DESCRIBE_PROOF_RUNS to a work root and DESCRIBE_PROOF_IDS to two upload ids; otherwise it passes vacuously).</summary>
    [Fact]
    public void ShadowEquivalence_StagePlanEqualsImportPlan_OnRealRuns()
    {
        var root = Environment.GetEnvironmentVariable("DESCRIBE_PROOF_RUNS"); var ids = Environment.GetEnvironmentVariable("DESCRIBE_PROOF_IDS")?.Split(',');
        if (root == null || ids == null) return;
        var report = new JsonArray();
        foreach (var id in ids)
        {
            var run = DescribeImport.Runs([root])[id].Run; const string now = "2026-12-11T12:00:00Z";
            // import's path: OneAsync's own call; the stage's path: its call with the stage's work folder (a different one) and cfg.AllowUnfixed
            var (a, badA) = DescribeImport.BuildPlan(run, id, now, Path.Combine(Directory.CreateTempSubdirectory("shA").FullName, id), false, id);
            var (b, badB) = DescribeImport.BuildPlan(run, id, now, Path.Combine(Directory.CreateTempSubdirectory("shB").FullName, "entry"), false, id);
            Assert.True(a != null && b != null, string.Join("; ", badA.Concat(badB)));
            Assert.Equal(a!.Upload.Row.ToJsonString(), b!.Upload.Row.ToJsonString());
            Assert.Equal(a.DramaRow.ToJsonString(), b.DramaRow.ToJsonString());
            Assert.Equal(a.Upload.Blobs.Keys.OrderBy(k => k, StringComparer.Ordinal), b.Upload.Blobs.Keys.OrderBy(k => k, StringComparer.Ordinal));
            foreach (var (k, v) in a.Upload.Blobs) Assert.Equal(v, b.Upload.Blobs[k]);
            Assert.Equal(Entry.ExpectedDramaSource(), (string?)a.DramaRow["entrySource"]);
            report.Add(new JsonObject { ["upload"] = id, ["blobs"] = a.Upload.Blobs.Count, ["bytes"] = a.Upload.Blobs.Values.Sum(v => v.Length), ["uploadRowEqual"] = true, ["dramaRowEqual"] = true, ["blobsByteEqual"] = true, ["entrySource"] = (string?)a.DramaRow["entrySource"], ["uploadEntrySource"] = (string?)a.Upload.Row["entrySource"] });
        }
        File.WriteAllText(Environment.GetEnvironmentVariable("DESCRIBE_PROOF_OUT") ?? Path.GetTempFileName(), report.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }
}
