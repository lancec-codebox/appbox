using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>0.13.171 (briefs/describe-stage-problems-repair.md): no check and no critic result refuses an entry; findings are a problem record, one repair call answers it, the entry is written with it.</summary>
public class DescribeProblemsTests
{
    /// <summary>A describe run folder that 0.13.170 refused: the male lead has no face and the description does not name the female lead.</summary>
    static string Run(string? critic = null)
    {
        var d = Directory.CreateTempSubdirectory("dprob").FullName;
        void W(string rel, string json) => File.WriteAllText(Path.Combine(d, rel), json);
        W("gate.json", """{"v":1,"pass":true,"reasons":[],"notes":[],"durationSeconds":3600,"lastLineSeconds":3590}""");
        W("result.json", """{"id":"up1","fixedUp":true,"fixup":"applied"}""");
        var roster = """{"v":1,"upload":"up1","characters":[{"id":"c1","zh":"林夏","en":"Lin Xia","alt":[],"who":"a bride"},{"id":"c2","zh":"周川","en":"Zhou Chuan","alt":[],"who":"the groom"}]}""";
        W("roster.windowed.json", roster); W("roster.fixed.json", roster);
        W("claims.fixed.json", """{"claims":[{"claim":"Lin Xia is reborn on her wedding day.","times":["0:00:10"]},{"claim":"Zhou Chuan waits at the altar.","times":["0:00:20"]}]}""");
        W("description.json", """{"title":{"en":"Reborn","zh":"重生"},"officialName":null,"description":{"en":"A bride wakes up on her wedding day."}}""");
        W("plot.json", """{"plotOutline":{"en":"Lin Xia is reborn."}}""");
        W("cast.json", """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":null,"actorEn":null,"who":"a bride"},{"c":"c2","role":"male lead","villain":false,"actor":null,"actorEn":null,"who":"the groom"}]}""");
        W("tags.json", """{"period":{"period":"modern","era":null,"why":"phones"},"tropes":[{"id":"rebirth","weight":"central","times":["0:00:10"],"why":"Lin Xia is reborn on her wedding day"}],"other":[],"wakesAs":null}""");
        W("faces.json", """{"faces":[{"face":0,"c":"c1","sure":"high","seen":200},{"face":1,"c":"?","sure":"low","seen":50}]}""");
        if (critic != null) W("critic.json", critic);
        return d;
    }
    static string Work() => Path.Combine(Directory.CreateTempSubdirectory("dprobw").FullName, "w");
    static List<JsonObject> Rows(string d, JsonArray? repairs = null)
    {
        var rows = new List<JsonObject>();
        var (p, bad) = WindowedEntry.Plan(d, "up1", "2026-12-08T00:00:00Z", Work(), false, problems: rows, repairs: repairs ?? []);
        Assert.NotNull(p); Assert.Empty(bad);
        return DescribeProblems.Number(rows);
    }

    sealed class Fake(Func<string, (int, string)> f) : HttpMessageHandler
    {
        public readonly List<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct); lock (Bodies) Bodies.Add(body);
            var (s, t) = f(body); return new HttpResponseMessage((HttpStatusCode)s) { Content = new StringContent(t, Encoding.UTF8, "application/json") };
        }
    }
    static string ToolAnswer(string args) => new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["tool_calls"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "record_repairs", ["arguments"] = args } }) } }), ["usage"] = new JsonObject { ["prompt_tokens"] = 900, ["completion_tokens"] = 80 } }.ToJsonString();
    static DescribeRunConfig Cfg(bool critic = false) => DescribeRunConfig.Resolve(null, new AiConfig(), k => k switch { "fixup-base-url" => "http://fixup.test/v1", "fixup-model" => "opus", "critic" => critic ? "on" : null, _ => null }, _ => null);

    /// <summary>X1: Run() with a third character c3 (minor) no claim names, and c4 (minor) a claim does name.</summary>
    static string RunWithExtras()
    {
        var d = Run();
        void W(string rel, string json) => File.WriteAllText(Path.Combine(d, rel), json);
        var roster = """{"v":1,"upload":"up1","characters":[{"id":"c1","zh":"林夏","en":"Lin Xia","alt":[],"who":"a bride"},{"id":"c2","zh":"周川","en":"Zhou Chuan","alt":[],"who":"the groom"},{"id":"c3","zh":"品酒师","en":"Liquor Expert","alt":[],"who":"an unnamed liquor expert"},{"id":"c4","zh":"慧秋","en":"Huiqiu","alt":[],"who":"a maid"}]}""";
        W("roster.windowed.json", roster); W("roster.fixed.json", roster);
        W("claims.fixed.json", """{"claims":[{"claim":"Lin Xia is reborn on her wedding day.","times":["0:00:10"]},{"claim":"Zhou Chuan waits at the altar.","times":["0:00:20"]},{"claim":"Huiqiu fetches the physician.","times":["0:00:30"]}]}""");
        W("cast.json", """{"cast":[{"c":"c1","role":"female lead","villain":false,"actor":null,"actorEn":null,"who":"a bride"},{"c":"c2","role":"male lead","villain":false,"actor":null,"actorEn":null,"who":"the groom"},{"c":"c3","role":"minor","villain":false,"actor":null,"actorEn":null,"who":"a liquor expert"},{"c":"c4","role":"minor","villain":false,"actor":null,"actorEn":null,"who":"a maid"}]}""");
        return d;
    }

    [Fact]
    public void An_extra_repair_repairs_the_row_and_leaves_the_character_out_of_the_entry_cast()
    {
        var d = RunWithExtras();
        var rows = Rows(d); var un = rows.Single(r => (string?)r["source"] == "check:unnamed-in-claims" && (string?)r["c"] == "c3"); int n = (int)un["n"]!;
        Assert.Contains("cast.role", un["allow"]!.AsArray().Select(x => (string)x!));
        var ok = DescribeProblems.Apply(d, rows, JsonNode.Parse($$"""[{"n":{{n}},"action":"repair","field":"cast.role","c":"c3","to":"Extra","why":"appears only in the Maotai sale scene"}]""")!.AsArray());
        Assert.True((bool)ok[0]!["applied"]!); Assert.Equal("extra", (string)ok[0]!["to"]!); Assert.Equal("minor", (string)ok[0]!["from"]!);
        var after = Rows(d, ok);
        Assert.DoesNotContain(after, r => (string?)r["source"] == "check:unnamed-in-claims" && (string?)r["c"] == "c3");
        var (plan, _) = WindowedEntry.Plan(d, "up1", "2026-12-08T00:00:00Z", Work(), false, problems: [], repairs: ok);
        var cast = JsonNode.Parse((string)plan!.Upload.Row["entryCast"]!)!.AsArray().Select(x => (string)x!["character"]!["en"]!).ToList();
        Assert.DoesNotContain("Liquor Expert", cast); Assert.Contains("Huiqiu", cast); Assert.Contains("Lin Xia", cast);
        Assert.Contains(JsonNode.Parse(File.ReadAllText(Path.Combine(d, "roster.fixed.json")))!["characters"]!.AsArray(), x => (string?)x!["id"] == "c3");   // still in the roster
    }

    [Fact]
    public void An_extra_repair_on_a_lead_or_a_named_character_is_refused()
    {
        var d = RunWithExtras();
        Assert.Contains("never made an extra", DescribeProblems.ExtraRefused(d, "c1"));   // lead
        Assert.Contains("a claim names c4", DescribeProblems.ExtraRefused(d, "c4"));     // Huiqiu is in a claim
        Assert.Null(DescribeProblems.ExtraRefused(d, "c3"));
        var rows = Rows(d); var nl = rows.FirstOrDefault(r => ((JsonArray?)r["allow"] ?? []).Any(x => (string?)x == "cast.role") && (string?)r["c"] == "c1");
        var fake = new JsonObject { ["n"] = 99, ["source"] = "check:x", ["c"] = "c1", ["allow"] = new JsonArray("cast.role"), ["status"] = "open" };
        var res = DescribeProblems.Apply(d, [.. rows, fake], JsonNode.Parse("""[{"n":99,"action":"repair","field":"cast.role","c":"c1","to":"extra","why":"x"}]""")!.AsArray());
        Assert.False((bool)res[0]!["applied"]!); Assert.Contains("lead or main", (string)res[0]!["dropped"]!);
        var bad = DescribeProblems.Apply(d, [.. rows, fake], JsonNode.Parse("""[{"n":99,"action":"repair","field":"cast.role","c":"c1","to":"walk-on","why":"x"}]""")!.AsArray());
        Assert.Contains("is not one of", (string)bad[0]!["dropped"]!);
    }
    [Fact]
    public void No_list_tag_is_a_problem_row_a_tags_repair_sets_them_and_a_bad_one_is_refused()
    {
        var d = Run();
        Assert.True(Windowed.HasListTags(JsonNode.Parse(File.ReadAllText(Path.Combine(d, "tags.json")))));
        Assert.DoesNotContain(Rows(d), r => (string?)r["source"] == "check:no-tags");
        File.WriteAllText(Path.Combine(d, "tags.json"), """{"period":{"period":"modern","era":null,"why":"phones"},"tropes":[],"other":[{"en":"weddings","zh":""}],"wakesAs":null}""");
        Assert.False(Windowed.HasListTags(JsonNode.Parse(File.ReadAllText(Path.Combine(d, "tags.json")))));
        var rows = Rows(d); var nt = rows.Single(r => (string?)r["source"] == "check:no-tags");
        Assert.Equal(["tags"], nt["allow"]!.AsArray().Select(x => (string)x!)); int n = (int)nt["n"]!;
        var bad = DescribeProblems.Apply(d, rows, JsonNode.Parse($$"""[{"n":{{n}},"action":"repair","field":"tags","c":null,"to":"Rebirth!!","why":"x"}]""")!.AsArray());
        Assert.Contains("tags must be list ids", (string)bad[0]!["dropped"]!);
        var ok = DescribeProblems.Apply(d, rows, JsonNode.Parse($$"""[{"n":{{n}},"action":"repair","field":"tags","c":null,"to":"rebirth:central, revenge","why":"Lin Xia is reborn at 0:00:10 and plans revenge"}]""")!.AsArray());
        Assert.True((bool)ok[0]!["applied"]!);
        var after = Rows(d, ok);
        Assert.DoesNotContain(after, r => (string?)r["source"] == "check:no-tags");
        var tags = JsonNode.Parse(File.ReadAllText(Path.Combine(d, WindowedEntry.Sub, "tags", "reply.txt")))!["tropes"]!.AsArray();
        Assert.Equal(["rebirth:central", "revenge:present"], tags.Select(t => $"{t!["id"]}:{t["weight"]}"));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(Path.Combine(d, "tags.json")))!["tropes"]!.AsArray());   // the run's own file is never changed
    }

    [Fact]
    public void The_faces_calls_raw_answer_goes_to_v3_faces_reply_txt()
    {
        var d = Run();
        File.WriteAllText(Path.Combine(d, "faces.reply.json"), """{"faces":[{"face":8,"c":"c1","portrait":0,"unfit":[1,2,3]}]}""");
        Rows(d);
        var rep = JsonNode.Parse(File.ReadAllText(Path.Combine(d, WindowedEntry.Sub, "faces", "reply.txt")))!;
        Assert.Equal(0, (int)rep["faces"]![0]!["portrait"]!);   // the answer as the model gave it, before the fold and the remap
    }

    [Fact]
    public void A_failing_check_is_a_problem_row_and_no_refusal()
    {
        var rows = Rows(Run());
        Assert.Contains(rows, r => (string?)r["source"] == "check:fl-named" && (string?)r["field"] == "description");
        Assert.Contains(rows, r => (string?)r["source"] == "check:lead-face" && (string?)r["c"] == "c2");
        Assert.All(rows, r => Assert.Equal("open", (string?)r["status"]));
    }

    [Fact]
    public void Repairs_apply_only_to_the_fields_a_problem_names()
    {
        var d = Run(); var rows = Rows(d);
        int fl = (int)rows.First(r => (string?)r["source"] == "check:fl-named")["n"]!, lf = (int)rows.First(r => (string?)r["source"] == "check:lead-face")["n"]!;
        var ans = JsonNode.Parse($$"""[{"n":{{fl}},"action":"repair","field":"title.en","c":null,"to":"Other","why":"x"},{"n":{{lf}},"action":"repair","field":"cast.face","c":"c1","to":"1","why":"x"},{"n":99,"action":"repair","field":"description","c":null,"to":"y","why":"x"}]""")!.AsArray();
        var listed = DescribeProblems.Apply(d, rows, ans);
        Assert.All(listed, x => Assert.False((bool)x!["applied"]!));
        Assert.Contains("is not one problem", (string)listed[0]!["dropped"]!);
        Assert.Contains("is about c2", (string)listed[1]!["dropped"]!);
        Assert.Contains("no problem 99", (string)listed[2]!["dropped"]!);
        var bad = DescribeProblems.Apply(d, rows, JsonNode.Parse($$"""[{"n":{{lf}},"action":"repair","field":"cast.face","c":"c2","to":"7","why":"x"}]""")!.AsArray());
        Assert.Contains("not one the faces step knows", (string)bad[0]!["dropped"]!);
    }

    [Fact]
    public async Task Repair_call_fixes_the_description_a_wrong_problem_stands_and_the_entry_carries_the_record()
    {
        var d = Run(); var rows = Rows(d);
        int fl = (int)rows.First(r => (string?)r["source"] == "check:fl-named")["n"]!, lf = (int)rows.First(r => (string?)r["source"] == "check:lead-face")["n"]!;
        var before = File.ReadAllText(Path.Combine(d, "description.json"));
        var fake = new Fake(body =>
        {
            var b = JsonNode.Parse(body)!;
            Assert.Equal("record_repairs", (string?)b["tool_choice"]!["function"]!["name"]);
            Assert.Equal("opus", (string?)b["model"]);
            var prompt = (string)b["messages"]![0]!["content"]!;
            Assert.Contains("may itself be wrong", prompt); Assert.DoesNotContain("# Transcript", prompt);
            return (200, ToolAnswer($$"""{"repairs":[{"n":{{fl}},"action":"repair","field":"description","c":null,"to":"Lin Xia, a bride, wakes up on her wedding day.","why":"the lead is Lin Xia"},{"n":{{lf}},"action":"stands","field":null,"c":null,"to":null,"why":"no face of the groom is shown"}]}"""));
        });
        var run = new WindowedRun(new HttpClient(fake), Cfg());
        var res = new JsonObject();
        Assert.Null(await run.ProblemsAsync("up1", d, res, default));
        Assert.Single(fake.Bodies);
        Assert.Equal(before, File.ReadAllText(Path.Combine(d, "description.json")));   // the run's own files are never changed
        var rec = JsonNode.Parse(File.ReadAllText(Path.Combine(d, DescribeProblems.File)))!;
        Assert.Equal((2, 1, 1, 0), ((int)rec["found"]!, (int)rec["repaired"]!, (int)rec["standing"]!, (int)rec["open"]!));
        Assert.Equal(1, (int)res["problems"]!["repaired"]!);
        var (p, bad) = WindowedEntry.Plan(d, "up1", "2026-12-08T00:00:00Z", Work(), false, problems: []);
        Assert.NotNull(p); Assert.Empty(bad);
        Assert.Equal("Lin Xia, a bride, wakes up on her wedding day.", (string)p!.Upload.Row["entryDescription"]!);
        var ep = JsonNode.Parse((string)p.Upload.Row["entryProblems"]!)!;
        Assert.Equal(1, (int)ep["standing"]!);
        Assert.Contains(ep["problems"]!.AsArray(), x => (string?)x!["status"] == "stands" && (string?)x["repair"]!["why"] == "no face of the groom is shown");
    }

    [Fact]
    public async Task No_problems_no_repair_call()
    {
        var d = Run();
        File.WriteAllText(Path.Combine(d, "description.json"), """{"title":{"en":"Reborn","zh":"重生"},"officialName":null,"description":{"en":"Lin Xia wakes up on her wedding day."}}""");
        File.WriteAllText(Path.Combine(d, "faces.json"), """{"faces":[{"face":0,"c":"c1","sure":"high","seen":200},{"face":1,"c":"c2","sure":"high","seen":50}]}""");
        var fake = new Fake(_ => throw new InvalidOperationException("no call expected"));
        var res = new JsonObject();
        Assert.Null(await new WindowedRun(new HttpClient(fake), Cfg()).ProblemsAsync("up1", d, res, default));
        Assert.Empty(fake.Bodies); Assert.Equal(0, (int)res["problems"]!["found"]!);
    }

    [Fact]
    public async Task A_429_on_the_repair_holds_and_a_failed_repair_still_leaves_every_row_open()
    {
        var d = Run();
        var held = await new WindowedRun(new HttpClient(new Fake(_ => (429, """{"error":{"code":"limit","message":"usage limit"}}"""))), Cfg()).ProblemsAsync("up1", d, new JsonObject(), default);
        Assert.Equal("held", (string?)held!["state"]); Assert.Equal("held", (string?)held["repair"]);
        var res = new JsonObject(); var lines = new List<string>();
        Assert.Null(await new WindowedRun(new HttpClient(new Fake(_ => (400, """{"error":{"code":"bad","message":"nope"}}"""))), Cfg(), error: lines.Add).ProblemsAsync("up1", d, res, default));
        Assert.Equal(2, (int)res["problems"]!["open"]!); Assert.Contains(lines, l => l.Contains("repair call did not run"));
    }

    [Fact]
    public void Critic_is_off_by_default_and_on_it_only_adds_rows()
    {
        Assert.NotEqual(true, Cfg().Critic);
        Assert.True(Cfg(critic: true).Critic);
        var off = Rows(Run());   // no critic.json: decision off, no critic rows, entry still planned
        Assert.DoesNotContain(off, r => (string?)r["source"] == "critic");
        var on = Rows(Run("""{"decision":"escalate","high":1,"steps":["story"],"problems":[{"step":"story","field":"claims","what":"swapped who slapped whom","times":["0:10:00"],"severity":"high"}]}"""));
        Assert.Contains(on, r => (string?)r["source"] == "critic" && (string?)r["severity"] == "high");
        Assert.Equal(off.Count + 1, on.Count);
    }

    [Fact]
    public void Repair_settings_default_to_the_fixups()
    {
        var c = DescribeRunConfig.Resolve(null, new AiConfig(), k => k switch { "fixup-base-url" => "http://fx/v1", "fixup-model" => "opus", _ => null }, _ => null);
        Assert.Equal(("http://fx/v1", "opus"), (c.RepairBaseUrl, c.RepairModel));
        var c2 = DescribeRunConfig.Resolve(null, new AiConfig(), k => k switch { "fixup-base-url" => "http://fx/v1", "repair-model" => "sonnet", _ => null }, _ => null);
        Assert.Equal("sonnet", c2.RepairModel);
    }
    [Fact]
    public void An_applied_repair_keeps_the_fields_value_before()
    {
        var d = Run(); var rows = Rows(d);
        int fl = (int)rows.First(r => (string?)r["source"] == "check:fl-named")["n"]!, lf = (int)rows.First(r => (string?)r["source"] == "check:lead-face")["n"]!;
        var listed = DescribeProblems.Apply(d, rows, JsonNode.Parse($$"""[{"n":{{fl}},"action":"repair","field":"description","to":"Lin Xia wakes up on her wedding day.","why":"x"},{"n":{{lf}},"action":"repair","field":"cast.face","c":"c2","to":"1","why":"x"}]""")!.AsArray());
        Assert.True((bool)listed[0]!["applied"]!);
        Assert.Equal("A bride wakes up on her wedding day.", (string?)listed[0]!["from"]);
        Assert.Equal("", (string?)listed[1]!["from"]);
        var settled = DescribeProblems.Settle(rows, Rows(d, listed), listed);
        Assert.Equal("A bride wakes up on her wedding day.", (string?)settled.First(r => (int)r["n"]! == fl)["repair"]!["from"]);
    }

    static JsonArray FaceBlocks(int faces) => new(Enumerable.Range(0, faces).SelectMany(f => Enumerable.Range(0, 4).Select(k => (JsonNode?)new JsonObject { ["type"] = "image", ["path"] = $"f{f}_{k}.jpg" })).ToArray());

    [Fact]
    public void Faces_fold_by_face_id_thirteen_rows_pair_thirteen_faces()
    {
        var blocks = FaceBlocks(13); var roster = new JsonArray();
        var fv = new JsonObject { ["faces"] = new JsonArray(Enumerable.Range(0, 13).Select(f => (JsonNode?)new JsonObject { ["face"] = f, ["c"] = $"c{f + 1}", ["sure"] = "high", ["times"] = new JsonArray() }).ToArray()) };
        Assert.Null(Windowed.FacesInvalid(fv, blocks));
        var fold = Windowed.FoldFaces(fv, blocks, roster)["faces"]!.AsArray();
        Assert.Equal(13, fold.Count);
        Assert.Equal("c4", (string?)fold.First(x => (int)x!["face"]! == 3)!["c"]);
        Assert.Equal("c13", (string?)fold.First(x => (int)x!["face"]! == 12)!["c"]);
        var labels = Windowed.FaceLabels(blocks);
        Assert.Equal("Face f3: 4 stills", labels[12]); Assert.Null(labels[13]);
    }

    [Fact]
    public void An_invalid_face_answer_is_named_not_folded()
    {
        var blocks = FaceBlocks(3);
        JsonObject A(params int[] ids) => new() { ["faces"] = new JsonArray(ids.Select(f => (JsonNode?)new JsonObject { ["face"] = f, ["c"] = "c1", ["sure"] = "high" }).ToArray()) };
        Assert.Contains("not shown", Windowed.FacesInvalid(A(0, 7), blocks));
        Assert.Contains("twice", Windowed.FacesInvalid(A(1, 1), blocks));
        Assert.Contains("rows for 3 faces", Windowed.FacesInvalid(A(0, 1, 2, 2), blocks));
        Assert.DoesNotContain(Windowed.FoldFaces(A(0, 7), blocks, new JsonArray())["faces"]!.AsArray(), x => (int)x!["face"]! == 7);
    }
}
