using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.138 the catalogue entry outside the AI steps: an export folder any model can answer, and an answer checked into the upload row's entry* properties.</summary>
public class EntryTests
{
    static string Job()
    {
        var d = Directory.CreateTempSubdirectory("entryjob").FullName;
        File.WriteAllText(Path.Combine(d, "info.json"), """{"title":"【全集】穿书女配 #短剧","duration":600,"description":"剧名：黑千金"}""");
        Directory.CreateDirectory(Path.Combine(d, "asr"));
        File.WriteAllText(Path.Combine(d, "asr", Transcribe.ModelName + ".zh.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\n老大，相亲对象到了\n\n01:02:03.000 --> 01:02:05.500\n我不嫁\n");
        Directory.CreateDirectory(Path.Combine(d, "cast"));
        File.WriteAllText(Path.Combine(d, "cast", "clusters.json"), """{"clusters":[{"id":3,"main":true,"screenSeconds":120.5,"first":1.0},{"id":7,"main":true,"screenSeconds":80,"first":30},{"id":9,"main":false,"screenSeconds":2,"first":5}]}""");
        File.WriteAllBytes(Path.Combine(d, "cast", "sheet_3.jpg"), [0xFF, 0xD8, 1]); File.WriteAllBytes(Path.Combine(d, "thumb.jpg"), [0xFF, 0xD8, 2]);
        return d;
    }

    [Fact]
    public async Task The_export_folder_has_the_prompt_the_whole_text_track_the_pictures_and_an_answer_template()
    {
        var job = Job(); var outDir = Path.Combine(Directory.CreateTempSubdirectory("entryout").FullName, "x");
        var video = new JsonObject { ["youtube"] = new JsonObject { ["title"] = "【全集】穿书女配 #短剧", ["channel"] = "玻璃糖劇場", ["description"] = "🎬 劇名：黑千金" }, ["grouping"] = new JsonObject { ["proposal"] = new JsonObject { ["joinUpload"] = "otherUpload1" } } };
        Directory.CreateDirectory(Path.Combine(job, "subs"));
        File.WriteAllText(Path.Combine(job, "subs", "en.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nBoss, Chloe's date is here\n");
        File.WriteAllText(Path.Combine(job, "subs", "en.auto.vtt"), "WEBVTT\n\n00:00:01.000 --> 00:00:03.000\nmachine words\n");
        var m = await Entry.ExportAsync(new LocalJob(job, "up1"), video, outDir, default, u => Task.FromResult<string?>(u == "otherUpload1" ? "Another title" : null));
        Assert.Equal(("up1", 2, "entry-3"), ((string)m["upload"]!, (int)m["cues"]!, (string)m["promptVersion"]!));
        Assert.Equal(["[0:00:01] 老大，相亲对象到了", "[1:02:03] 我不嫁"], File.ReadAllLines(Path.Combine(outDir, "text.zh.txt")));
        Assert.Empty((JsonArray)m["images"]!); Assert.False(Directory.Exists(Path.Combine(outDir, "images")));   // text only by default (owner: no pictures for the model)
        var withPics = await Entry.ExportAsync(new LocalJob(job, "up1"), video, outDir + "b", default, null, withImages: true);
        Assert.Equal(["images/thumb.jpg", "images/sheet_3.jpg"], ((JsonArray)withPics["images"]!).Select(x => (string)x!)); Assert.True(File.Exists(Path.Combine(outDir + "b", "images", "sheet_3.jpg")));
        Assert.DoesNotContain("sheet_3", File.ReadAllText(Path.Combine(outDir + "b", "prompt.md")));
        var prompt = File.ReadAllText(Path.Combine(outDir, "prompt.md"));
        Assert.Equal(["[0:00:01] Boss, Chloe's date is here"], File.ReadAllLines(Path.Combine(outDir, "subs.en.txt"))); Assert.False(File.Exists(Path.Combine(outDir, "subs.en.auto.txt")));   // the uploader's track, not YouTube's machine captions
        Assert.Contains("`subs.en.txt` (en, 1 lines)", File.ReadAllText(Path.Combine(outDir, "prompt.md")));
        Assert.Contains("玻璃糖劇場", prompt); Assert.Contains("text.zh.txt", prompt); Assert.Contains("otherUpload1 \"Another title\"", prompt); Assert.Contains("answer.json", prompt); Assert.DoesNotContain("{upload}", prompt);
        var ex = JsonNode.Parse(File.ReadAllText(Path.Combine(outDir, "answer.example.json")))!;
        Assert.Equal((1, "up1"), ((int)ex["v"]!, (string)ex["upload"]!)); Assert.Null(ex["cast"]![0]!["cluster"]);
    }

    static JsonObject Answer() => (JsonObject)JsonNode.Parse("""
        {"v":1,"upload":"up1","source":"test","title":{"en":"She Walks Away From the Script","zh":"穿书女配不走剧情"},"officialName":{"zh":"黑千金每天都在线打脸","en":"The Black-Hearted Heiress"},
         "description":{"en":"Waking up as a novel's doomed side character, she drops the hero and marries into a powerful family instead."},
         "plotOutline":{"en":"Part one. Part two. The ending."},
         "cast":[{"role":"female lead","cluster":3,"character":{"en":"Lin Wan","zh":"林婉"},"actor":"Lin Junyi","who":"a novel's side character"},{"role":"male lead","cluster":null,"character":{"en":"Gu Yan","zh":"顾言"},"actor":null,"who":"heir"}],
         "cues":null}
        """)!.AsObject();

    [Fact]
    public async Task A_good_answer_becomes_the_upload_rows_entry_properties_and_nothing_is_written_without_write()
    {
        var p = Entry.Check(Answer(), "up1", 600, [3, 7], "2026-12-02T23:00:00Z");
        Assert.Equal(("She Walks Away From the Script", "穿书女配不走剧情", "黑千金每天都在线打脸", "Part one. Part two. The ending.", "", "test", 1), ((string)p.Row["entryTitle"]!, (string)p.Row["entryTitleZh"]!, (string)p.Row["entryNameZh"]!, (string)p.Row["entryPlotOutline"]!, (string)p.Row["entryPlotBlob"]!, (string)p.Row["entrySource"]!, (int)p.Row["entryVersion"]!));
        Assert.Equal(2, JsonNode.Parse((string)p.Row["entryCast"]!)!.AsArray().Count); Assert.Empty(p.Blobs);
        Assert.All(p.Row.Select(kv => kv.Key), k => Assert.Contains(k, Entry.UploadFields));
        var store = new FakeStore(); var table = new FakeMediaTable();
        Assert.Equal(1, await Entry.WriteAsync(store, new Paths("index/"), table, p, default));
        Assert.Equal("She Walks Away From the Script", (string)table.Props("upload", "up1")!["entryTitle"]!);
    }

    [Fact]
    public void Patterns_see_fullwidth_and_other_variant_punctuation_as_the_plain_kind_and_credits_are_read_from_role_lines()
    {
        Assert.Equal("FL:Lin Junyi/林君怡 - A&B(x),y", Entry.Fold("ＦＬ：Lin Junyi／林君怡 — Ａ＆Ｂ（x）、y"));
        Assert.Equal(["Lin Junyi", "林君怡", "Li Yutong", "李昱潼", "尤洋", "胡家豪"], Entry.ActorCredits("🎬 劇名：黑千金\n💃 FL：Lin Junyi/林君怡\n🕴 ML: Li Yutong / 李昱潼\n主演 — 尤洋、胡家豪\n#短劇"));
        Assert.Equal(["ＭＬ：胡家豪"], Entry.CommentsNamingActors(["ＭＬ：胡家豪", "男主帥"]));   // a comment written with fullwidth letters and colon
    }

    [Fact]
    public async Task Comments_that_name_the_actors_go_to_the_export_and_questions_do_not()
    {
        Assert.Equal(["ML : Bo/Bai ChengJun 柏程俊 &   FL : You Yang 尤洋", "女主：黎晟萱", "FL - You Yang", "男主 —胡家豪"],
            Entry.CommentsNamingActors(["ML : Bo/Bai ChengJun 柏程俊 &   FL : You Yang 尤洋", "男女主角演員叫什麼名字", "请问男主叫什么名字，男主还有别的戏吗？", "男主帥❤女主美❤", "女主：黎晟萱", "主演是尤洋和胡家豪", "女主是谁？", "FL - You Yang", "男主 —胡家豪", "女主：？"]));   // a colon or a dash only (owner): "主演是..." does not count
        // a question for a name that was answered: the question with its replies; an unanswered one is left out; second leads and villains count
        var qa = Entry.CommentsNamingActors(new List<Entry.Comment> { new("q1", "root", "男主叫什么名字？"), new("r1", "q1", "李昱潼"), new("r2", "q1", "同求"), new("q2", "root", "女主是谁？"), new("v1", "root", "反派 - 陈婉婷演得好"), new("s1", "root", "2ML: Qing Chuan 清川") });
        Assert.Equal(["Q: 男主叫什么名字？\n  reply: 李昱潼\n  reply: 同求", "反派 - 陈婉婷演得好", "2ML: Qing Chuan 清川"], qa);
        var job = Job(); Directory.CreateDirectory(Path.Combine(job, "comments"));
        File.WriteAllText(Path.Combine(job, "comments", "20261129T121101Z.json"), """{"v":1,"count":3,"comments":[{"text":"男主帥❤女主美❤"},{"text":"ML: Hu Jia Hao / 胡家豪  FL: Li Sheng Xuan / 黎晟萱"},{"text":"女主叫什么名字"}]}""");
        var outDir = Path.Combine(Directory.CreateTempSubdirectory("entryout").FullName, "c");
        var m = await Entry.ExportAsync(new LocalJob(job, "up1"), null, outDir, default);
        Assert.Equal((3, 1), ((int)m["comments"]!, (int)m["commentsNamingActors"]!));
        Assert.Equal(["ML: Hu Jia Hao / 胡家豪  FL: Li Sheng Xuan / 黎晟萱"], File.ReadAllLines(Path.Combine(outDir, "comments.txt")));
        Assert.Contains("`comments.txt`, 1 item(s) from the 3 stored comments", File.ReadAllText(Path.Combine(outDir, "prompt.md")));
        var none = await Entry.ExportAsync(new LocalJob(Job(), "up2"), null, outDir + "2", default);
        Assert.False(File.Exists(Path.Combine(outDir + "2", "comments.txt"))); Assert.Contains("none (0 comment(s) stored", File.ReadAllText(Path.Combine(outDir + "2", "prompt.md")));
    }

    [Fact]
    public void A_characters_face_is_the_cluster_on_screen_while_it_speaks_measured_against_how_often_it_is_on_screen_at_all()
    {
        // 40 lines of 2 s each; cluster 1 (the female lead) speaks the even lines, cluster 2 the odd ones; cluster 5 (the male lead's face) is on screen in every line: it must not take anyone's face
        var track = Enumerable.Range(0, 40).Select(i => new SpeakerFaces.Line(i * 10, i * 10 + 2)).ToList();
        var faces = new List<SpeakerFaces.Face>();
        for (int i = 0; i < 40; i++) { faces.Add(new(i * 10 + 1, i % 2 == 0 ? 1 : 2)); faces.Add(new(i * 10 + 1, 5)); }
        var speaks = new Dictionary<string, IReadOnlyList<double>> { ["her"] = Enumerable.Range(0, 10).Select(i => i * 20.0).ToList(), ["him"] = Enumerable.Range(0, 10).Select(i => i * 20.0 + 10.4).ToList(), ["nobody"] = [9999] };
        var m = SpeakerFaces.Assign(speaks, track, faces);
        Assert.Equal((1, "strong", 10), (m["her"].Cluster, m["her"].Confidence, m["her"].Lines)); Assert.Equal((2, "strong"), (m["him"].Cluster, m["him"].Confidence));
        Assert.Equal((null, "none", 0), (m["nobody"].Cluster, m["nobody"].Confidence, m["nobody"].Lines));
        Assert.Equal(3723, SpeakerFaces.Seconds(JsonValue.Create("1:02:03"))); Assert.Equal(62, SpeakerFaces.Seconds(JsonValue.Create("[1:02]"))); Assert.Null(SpeakerFaces.Seconds(JsonValue.Create("soon")));
        // through an answer: speaks are kept, the matched cluster and the cast step's portrait go into the leads
        var a = Answer(); a["cast"]![0]!["speaks"] = new JsonArray(Enumerable.Range(0, 10).Select(i => (JsonNode)JsonValue.Create($"0:{i * 20 / 60:D2}:{i * 20 % 60:D2}")).ToArray());
        var p = Entry.Check(a, "up1", 600, null, "t"); var lines = Entry.ApplyFaces(p, track, faces);
        var l0 = JsonNode.Parse((string)p.Row["entryCast"]!)![0]!;
        Assert.Equal(3, (int)l0["cluster"]!);   // the answer gave cluster 3: kept, not matched
        a["cast"]![0]!["cluster"] = null; p = Entry.Check(a, "up1", 600, null, "t"); Entry.ApplyFaces(p, track, faces);
        l0 = JsonNode.Parse((string)p.Row["entryCast"]!)![0]!;
        Assert.Equal((1, "cast/portrait_1.jpg", "strong"), ((int)l0["cluster"]!, (string)l0["portrait"]!, (string)l0["face"]!["confidence"]!));
    }

    [Fact]
    public void A_long_plot_and_cues_go_to_blobs_and_a_bad_answer_names_every_problem()
    {
        var a = Answer(); a["plotOutline"]!["en"] = new string('x', Entry.TableTextMax + 1);
        a["cues"] = JsonNode.Parse("""[{"start":1,"end":3,"en":"Boss, your date is here."},{"start":3723,"end":3725.5,"en":"I won't marry."}]""");
        var p = Entry.Check(a, "up1", 600 * 7, [3, 7], "t");
        Assert.Equal(("", "entry/plot.en.txt", "entry/cues.en.json"), ((string)p.Row["entryPlotOutline"]!, (string)p.Row["entryPlotBlob"]!, (string)p.Row["entryCuesBlob"]!));
        Assert.Equal(["entry/cues.en.json", "entry/plot.en.txt"], p.Blobs.Keys.OrderBy(k => k, StringComparer.Ordinal));
        var b = Answer(); b["upload"] = "other"; b["title"]!["en"] = "穿书"; b["description"]!["en"] = ""; b["cast"]![0]!["cluster"] = 42; b["cast"]![0]!["role"] = "hero"; b["cast"]![1]!["role"] = "main"; b["source"] = "";
        var ex = Assert.Throws<ArgumentException>(() => Entry.Check(b, "up1", 600, [3, 7], "t"));
        foreach (var w in new[] { "upload must be", "title.en has Chinese", "description.en is empty", "cluster 42", "\"hero\"", "no female lead", "source is empty" }) Assert.Contains(w, ex.Message);
    }
}
