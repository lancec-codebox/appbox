using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.138 the catalogue entry by hand or by any model (owner, 2026-12-02: "something that can spit out a manifest ... that you could send to your Haiku ... (so not going through hexad)";
/// "our generated description and title should go directly into Azure Table as top-level fields").
/// <para><see cref="ExportAsync"/> writes one folder per upload: <c>prompt.md</c> (from Prompts/entry.yaml), <c>text.zh.txt</c> (the whole text track, <c>[h:mm:ss] text</c>), <c>cues.zh.json</c>,
/// <c>manifest.json</c> and <c>answer.example.json</c>: text only (the pictures only with <c>--images</c>, and the prompt never asks for them). Whoever answers writes <c>answer.json</c>.</para>
/// <para><see cref="Check"/> turns an answer into a <see cref="Plan"/>: the <c>upload</c> row's <c>entry*</c> properties, and the blobs for what does not fit a table property.
/// <see cref="WriteAsync"/> writes a plan (the command does only with <c>--write</c>).</para>
/// </summary>
public static class Entry
{
    public const int V = 1;
    public const string AnswerFile = "answer.json";
    /// <summary>The <c>upload</c> row properties an entry writes (docs/media-table.md names each).</summary>
    /// <summary>0.13.174: the entry format: 4 = v3 plus the pictures (entry/cover.jpg, entry/portraits/&lt;face&gt;.jpg; entryCover, entryCoverCast, entryCoverWhy).</summary>
    public const int EntryVersion = 4;
    /// <summary>0.13.174: what a writer reads first (one point get) to skip an upload whose entry is already this version from this source.</summary>
    public static readonly string[] VersionFields = ["entryVersion", "entrySource"];

    /// <summary>The pipeline part of an entry's source: the prompt versions of the steps that make it.</summary>
    static string V2Source() => "pipeline: " + string.Join(", ", new[] { "roster", "faces", "story", "summary", "cast" }.Select(n => PromptFile.Load(n).Version));

    /// <summary>0.13.190: the entryVersion and entrySource a v3 entry written now carries on its drama row (the row the skip check reads), known BEFORE any model call: the version check of a live write needs no run.</summary>
    public static string ExpectedDramaSource() => V2Source() + DramaSourceTail;
    /// <summary>What the v3 steps add to the pipeline source; the drama row's entrySource is V2Source + this (the upload row's later gets the windowed suffix, the drama row's never does).</summary>
    public const string DramaSourceTail = ", review, tags, critic";
    public const string DramaPartition = "drama";
    public static readonly string[] UploadFields = ["entryTitle", "entryTitleZh", "entryName", "entryNameZh", "entryDescription", "entryPlotOutline", "entryPlotBlob", "entryCast", "entryCuesBlob", "entryClaimsBlob", "entrySource", "entryAt", "entryVersion"];
    /// <summary>A table string property holds at most 32,767 characters; a plot outline over this goes to a blob (entry/plot.en.txt) instead.</summary>
    public const int TableTextMax = 32000;
    public static readonly string[] Roles = [RoleLabels.Lead, "main"];   // 2026-12-21: ungendered
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>One stored comment: its id, the id of the comment it answers ("root" for a top-level one), its text.</summary>
    public sealed record Comment(string Id, string Parent, string Text);

    /// <summary>
    /// Text as patterns see it (owner, 2026-12-02: "What is this character '：' ... we need to account for it as an alternative to a normal colon"; "Might be other ones as well"): NFKC turns
    /// fullwidth letters, digits and punctuation into the plain ones (ＦＬ：→FL:, ／, ＆, （）, the ideographic space), every dash form becomes '-' and the list comma 、 a ','. Only for matching:
    /// what is kept or shown is the original text.
    /// </summary>
    public static string Fold(string s) => Dashes.Replace(s.Normalize(System.Text.NormalizationForm.FormKC), "-").Replace('、', ',');
    static readonly System.Text.RegularExpressions.Regex Dashes = new(@"[\u2010-\u2015\u2212\uFE58\uFE63]", System.Text.RegularExpressions.RegexOptions.Compiled);

    // a role: the leads, the second leads and the villains (owner, 2026-12-02: "We can also include second lead / villain names")
    const string RoleWord = @"(?:\b(?:FL|ML|SFL|SML|2FL|2ML|FL2|ML2)\b|second (?:male |female )?lead|villain(?:ess)?|女主角?|男主角?|女一|男一|女二|男二|女配|男配|反派|主演|演员|演員|\bcast\b)";
    static readonly System.Text.RegularExpressions.Regex NamesActor = new(RoleWord + @"\s*[:：\-–—－]\s*(?![吗嗎呢？?什谁誰哪])[\p{IsCJKUnifiedIdeographs}A-Za-z][\p{IsCJKUnifiedIdeographs}A-Za-z .·]{1,30}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);
    static readonly System.Text.RegularExpressions.Regex AsksName = new(RoleWord + @"[^\n]{0,20}?(?:叫什么|叫什麼|叫啥|名字|是谁|是誰|哪位|\bname\b|\bwho\b)|(?:\bname\b|\bwho\b|叫什么|叫什麼|名字|是谁|是誰)[^\n]{0,20}?" + RoleWord, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 0.13.138 the comments that say who plays whom, found without AI (owner, 2026-12-02: "the leads names are often mentioned there"; "comments that include role words and words for asking name
    /// that also have responses"): (1) a role word (lead, second lead, villain), then a colon or a dash (whitespace either side), then a name ("ML: Hu Jiahao", "女主：黎晟萱", "FL - You Yang");
    /// (2) a question for a role's name ("男主叫什么名字？", "who is the FL?") that has replies: the question with its replies (the answer is usually there). A comment that only mentions a role does
    /// not count, nor a question nobody answered. Each item is one line ("Q: ..." then "  reply: ..." lines for a question). On a sample of 80 uploads on 2026-12-02: 39 had comments, the uploader's
    /// description named the actors in 12, and comments named them in about 4 more.
    /// </summary>
    public static List<string> CommentsNamingActors(IReadOnlyList<Comment> comments, int max = 20)
    {
        static string One(string t) { t = t.Replace('\n', ' ').Trim(); return t.Length > 300 ? t.Head(300) + "..." : t; }
        var replies = comments.Where(c => c.Parent != "root").GroupBy(c => c.Parent).ToDictionary(g => g.Key, g => g.ToList());
        var res = new List<string>(); var seen = new HashSet<string>();
        foreach (var c in comments)
        {
            if (res.Count >= max) break;
            if (string.IsNullOrWhiteSpace(c.Text)) continue;
            var folded = Fold(c.Text);
            if (NamesActor.IsMatch(folded)) { if (seen.Add(One(c.Text))) res.Add(One(c.Text)); continue; }
            if (c.Parent == "root" && AsksName.IsMatch(folded) && replies.TryGetValue(c.Id, out var rs) && rs.Count > 0 && seen.Add("Q: " + One(c.Text)))
                res.Add("Q: " + One(c.Text) + "\n" + string.Join("\n", rs.Take(6).Select(r => "  reply: " + One(r.Text))));
        }
        return res;
    }
    /// <summary>
    /// The actors a text credits on a role line ("💃 FL：Lin Junyi/林君怡", "主演 — 尤洋、胡家豪"): the names after a role word and a colon or dash, split at / , & | and "and".
    /// From the uploader's description these are the ACTORS: the roster check uses them to refuse an actor's name given as a character's other name.
    /// </summary>
      /// <summary>The credited persons of the role lines (one <see cref="CreditPerson"/> each, in the order written); a person named on two lines once.</summary>
      public static List<CreditPerson> CreditPersons(string? text)
      {
          var res = new List<CreditPerson>();
          foreach (var line in Fold(text ?? "").Split('\n'))
              foreach (System.Text.RegularExpressions.Match m in CreditLine.Matches(line))
                  foreach (var p in CreditNames.Persons(m.Groups[1].Value))
                      if (!res.Any(x => x.Names.Intersect(p.Names).Any())) res.Add(p);
          return res;
      }
      public static List<string> ActorCredits(string? text)
    {
        var res = new List<string>();
        foreach (var line in Fold(text ?? "").Split('\n'))
            foreach (System.Text.RegularExpressions.Match m in CreditLine.Matches(line))
                foreach (var person in CreditNames.Persons(m.Groups[1].Value))   // 2026-12-21: one person per slot entry; "A / B" of two persons is two names, never one
                    foreach (var n in person.Names)
                        if (n.Length >= 2 && n.Length <= 30 && !res.Contains(n)) res.Add(n);
        return res;
    }
    static readonly System.Text.RegularExpressions.Regex CreditLine = new(RoleWord + @"\s*[:\-]\s*([^\n#]{2,80})", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Whether a comment says a role word at all ("ML", "男主", "second lead", "villain", "cast"): the leads step packs these threads first when the comment block must be cut.</summary>
    public static bool NamesRole(string text) => RoleWordOnly.IsMatch(Fold(text ?? ""));
    static readonly System.Text.RegularExpressions.Regex RoleWordOnly = new(RoleWord, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The same over plain texts (no replies known).</summary>
    public static List<string> CommentsNamingActors(IEnumerable<string> texts, int max = 20) => CommentsNamingActors(texts.Select((t, i) => new Comment("c" + i, "root", t)).ToList(), max);

    public static async Task<List<Comment>> CommentsAsync(IJobSource src, CancellationToken ct)
    {
        var all = new List<Comment>(); var ids = new HashSet<string>();
        foreach (var f in await src.ListAsync("comments/", ct))
            if (f.EndsWith(".json") && await src.ReadAsync(f, ct) is { } b)
                try
                {
                    foreach (var c in (JsonNode.Parse(b)?["comments"] as JsonArray) ?? [])
                        if ((string?)c?["text"] is { Length: > 0 } t) { var id = (string?)c!["id"] ?? ("c" + all.Count); if (ids.Add(id)) all.Add(new Comment(id, (string?)c["parent"] ?? "root", t)); }   // rounds repeat comments: once each
                }
                catch (JsonException) { }
        return all;
    }

    /// <summary>The language of a track's text: "zh" when at least a third of its letters are Chinese, "en" when most are Latin, else null (unknown: the label stands).</summary>
    public static string? TrackLanguage(IEnumerable<string> lines)
    {
        int han = 0, latin = 0;
        foreach (var ch in lines.SelectMany(l => l)) if (ch >= '㐀' && ch <= '鿿') han++; else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
        var all = han + latin; if (all < 20) return null;
        return han * 3 >= all ? "zh" : latin * 2 > all ? "en" : null;
    }

    /// <summary>Cues with their exact times as JSON: [{start, end, text}].</summary>
    public static string CuesJson(IEnumerable<ShapeCue> cues) => new JsonArray(cues.Select(c => (JsonNode)new JsonObject { ["start"] = Math.Round(c.Start, 2), ["end"] = Math.Round(c.End, 2), ["text"] = c.Text }).ToArray()).ToJsonString(Pretty);

    static string Clock(double s) { int t = (int)Math.Max(0, s); return $"{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}"; }
    static bool HasHan(string? s) => s != null && s.Any(c => c >= '㐀' && c <= '鿿');

    /// <summary>Writes the export folder for one upload; returns the manifest. <paramref name="video"/> is the upload's video.json (null: what info.json says).</summary>
    /// <param name="withImages">Also copy the pictures (thumbnail, face contact sheets) into images/ for whoever wants them; the prompt never asks for them (owner, 2026-12-02: "Haiku should not have to look at the images").</param>
    public static async Task<JsonObject> ExportAsync(IJobSource src, JsonObject? video, string outDir, CancellationToken ct, Func<string, Task<string?>>? otherTitle = null, bool withImages = false, string step = "entry", IReadOnlyCollection<string>? hide = null)
    {
        if (hide is { Count: > 0 }) src = new HidingJob(src, hide);   // owner: "simulate the case where we don't have burn-in subs or downloaded captions"
        if (step is not ("entry" or "roster")) throw new ArgumentException($"step \"{step}\": entry or roster");
        Directory.CreateDirectory(outDir);
        var images = withImages ? Path.Combine(outDir, "images") : Path.Combine(Path.GetTempPath(), "indexnode", "entry-" + Guid.NewGuid().ToString("N")[..8]);
        DescribeInput d;
        try { d = await DescribeJob.GatherAsync(src, images, ct); }   // the same inputs describe uses; refuses an upload with no text or no duration
        finally { if (!withImages) try { Directory.Delete(images, true); } catch { } }
        var yt = video?["youtube"] as JsonObject;
        // the uploader's own subtitle tracks (download: subs/<lang>.vtt; ".auto" are YouTube's machine captions, left out): the whole track as text for each
        var subs = new List<string>(); var tracks = new List<(string Lang, IReadOnlyList<ShapeCue> Cues)>();
        foreach (var f in (await src.ListAsync("subs/", ct)).Where(f => f.EndsWith(".vtt") && !f.EndsWith(".auto.vtt") && f.Count(ch => ch == '/') == 1).Distinct(StringComparer.Ordinal).OrderBy(f => f, StringComparer.Ordinal))   // directly under subs/: subs/ai/ is our own translation, never the uploader's
            if (await src.ReadAsync(f, ct) is { } sb && DescribeJob.TextCues(sb) is { Count: > 0 } sc)
            {
                // the label is the uploader's and can be wrong (8FIX2oCdyEY: an English track labelled zh-Hant): the file is named by the language of its text
                var label = Path.GetFileNameWithoutExtension(f); var lang = TrackLanguage(sc.Select(c => c.Text)) is { } det && det != label.Split('-')[0] ? det : label;
                var name = $"subs.{lang}.txt"; for (int k = 2; File.Exists(Path.Combine(outDir, name)) && subs.Any(x => x.Contains(name)); k++) name = $"subs.{lang}-{k}.txt";
                TextFile.WriteAllText(Path.Combine(outDir, name), string.Join('\n', sc.Select(c => $"[{Clock(c.Start)}] {c.Text.Replace('\n', ' ')}")) + "\n");
                tracks.Add((lang, sc));
                TextFile.WriteAllText(Path.Combine(outDir, $"cues.{Path.GetFileNameWithoutExtension(name)}.json"), CuesJson(sc));   // exact times, for the chunk step
                subs.Add($"`{name}` ({lang}, {sc.Count} lines" + (lang != label ? $"; labelled {label} by the uploader" : "") + ")");
            }
        // English subtitles burned into the picture (OCR keeps them apart: ocr/subs.en.vtt) when the uploader gave no English track: an English track of their own, "en-ocr"
        // (2026-12-03, A7JJrtF9JRw: 3410 English lines on screen, 13 Chinese captions; the describe steps saw no dialogue; owner: "I saw quite a few on-screen dialogue examples")
        if (!tracks.Any(t => t.Lang.StartsWith("en")) && DescribeJob.TextCues(await src.ReadAsync("ocr/subs.en.vtt", ct)) is { Count: >= 100 } oen)
        {
            TextFile.WriteAllText(Path.Combine(outDir, "subs.en-ocr.txt"), string.Join('\n', oen.Select(c => $"[{Clock(c.Start)}] {c.Text.Replace('\n', ' ')}")) + "\n");
            TextFile.WriteAllText(Path.Combine(outDir, "cues.subs.en-ocr.json"), CuesJson(oen));
            tracks.Add(("en-ocr", oen)); subs.Add($"`subs.en-ocr.txt` (English subtitles burned into the picture, read by OCR: words can run together; {oen.Count} lines)");
        }
        // our transcript (speech recognition) as its own file: in the text track it only fills the gaps between burned-in lines (owner: "Where does the transcription appear?")
        var ocrCues = DescribeJob.TextCues(await src.ReadAsync("ocr/subs.zh.vtt", ct));
        var asrCues = DescribeJob.TextCues(await src.ReadAsync("asr/" + Transcribe.ModelName + ".zh.vtt", ct));
        if (ocrCues.Count > 0) TextFile.WriteAllText(Path.Combine(outDir, "cues.ocr.json"), CuesJson(ocrCues));
        if (asrCues.Count > 0)
        {
            TextFile.WriteAllText(Path.Combine(outDir, "asr.zh.txt"), string.Join('\n', asrCues.Select(c => $"[{Clock(c.Start)}] {c.Text.Replace('\n', ' ')}")) + "\n");
            TextFile.WriteAllText(Path.Combine(outDir, "cues.asr.json"), CuesJson(asrCues));
        }
        // the main face clusters on screen at each keyframe (cast/faces.json, clusters marked main in cast/clusters.json): the chunk step shows them beside each line (owner: face hints)
        if (await src.ReadAsync("cast/clusters.json", ct) is { } clb && await src.ReadAsync("cast/faces.json", ct) is { } fab)
        {
            var mainIds = (JsonNode.Parse(clb)?["clusters"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (bool?)c["main"] == true).Select(c => (int)c["id"]!).ToHashSet();
            var kf = (JsonNode.Parse(fab)?["faces"] as JsonArray ?? []).OfType<JsonObject>().Where(f => f["t"] != null && mainIds.Contains((int?)f["cluster"] ?? -1))
                .Select(f => (JsonNode)new JsonObject { ["t"] = Math.Round((double)f["t"]!, 2), ["cluster"] = (int)f["cluster"]! }).ToArray();
            if (kf.Length > 0) TextFile.WriteAllText(Path.Combine(outDir, "faces.json"), new JsonArray(kf).ToJsonString());
        }
        var allComments = await CommentsAsync(src, ct); var naming = CommentsNamingActors(allComments);
        if (naming.Count > 0) TextFile.WriteAllText(Path.Combine(outDir, "comments.txt"), string.Join("\n", naming) + "\n");
        if (allComments.Count > 0) TextFile.WriteAllText(Path.Combine(outDir, Leads.AllComments), Leads.ToJson(allComments));   // the leads step reads ALL of them (comments.txt stays the filtered list for the prompts)
        string ytTitle = (string?)yt?["title"] ?? d.Title, channel = (string?)yt?["channel"] ?? "", ytDesc = (string?)yt?["description"] ?? d.Description;
        TextFile.WriteAllText(Path.Combine(outDir, "text.zh.txt"), string.Join('\n', d.Cues.Select(c => $"[{Clock(c.Start)}] {c.Text.Replace('\n', ' ')}")) + "\n");
        TextFile.WriteAllText(Path.Combine(outDir, "cues.zh.json"), new JsonArray(d.Cues.Select(c => (JsonNode)new JsonObject { ["start"] = Math.Round(c.Start, 2), ["end"] = Math.Round(c.End, 2), ["zh"] = c.Text }).ToArray()).ToJsonString(Pretty));
        var pics = new List<string>();
        if (withImages) { if (d.Thumb != null) pics.Add("images/thumb.jpg"); foreach (var c in d.Clusters) if (d.Sheets.ContainsKey(c.Id)) pics.Add($"images/sheet_{c.Id}.jpg"); if (d.PosterSheet != null) pics.Add("images/poster_sheet.jpg"); }
        // another upload of the same drama (the group step joined this one to it): its YouTube title is one more candidate, never the truth
        var g = video?["grouping"] as JsonObject; var join = (string?)g?["proposal"]?["joinUpload"] ?? (string?)g?["joinUpload"];
        var others = new JsonArray();
        if (join != null && otherTitle != null && await otherTitle(join) is { } ot) others.Add(new JsonObject { ["upload"] = join, ["youtubeTitle"] = ot });
        var pf = PromptFile.Load(step);
        var prompt = new StringBuilder();
        if (step == "roster")
        {
            var inputs = new Dictionary<string, string>
            {
                ["upload"] = src.JobId, ["youtubeTitle"] = ytTitle, ["channel"] = channel.Length > 0 ? channel : "(unknown)", ["youtubeDescription"] = string.IsNullOrWhiteSpace(ytDesc) ? "(none)" : ytDesc.Trim(),
                ["duration"] = $"{Clock(d.Duration)} ({d.Duration:0} s)", ["credits"] = d.Credits.Count == 0 ? "none" : string.Join(" | ", d.Credits),
                ["textSource"] = ocrCues.Count > 0 ? "burned-in subtitles read by OCR; a line that starts with ~ is from speech recognition, where no subtitle was on screen" : "speech recognition only (no subtitles were on screen), so names may be misheard",
                ["comments"] = naming.Count == 0 ? "none" : "\n" + string.Join("\n", naming.Select(n => "  " + n.Replace("\n", "\n  "))),
            };
            TextFile.WriteAllText(Path.Combine(outDir, Roster.PromptFileName), Roster.FullPrompt(pf, inputs, d.Cues, tracks, src.JobId, ocrCues.Count == 0 ? null : d.Cues.Select(c => !ocrCues.Any(o => Math.Min(o.End, c.End) - Math.Max(o.Start, c.Start) > 0.1)).ToArray()));   // roster-7's face rows are off (owner: "Let's go back to a normal roster"): they pushed the prompt past ~95k tokens, where the price was 5x, and paired faces worse than the pieces
        }
        else
        {
        prompt.AppendLine(pf.Text("intro")).AppendLine();
        prompt.AppendLine(pf.Fill("inputs", new Dictionary<string, string>
        {
            ["upload"] = src.JobId, ["youtubeTitle"] = ytTitle, ["channel"] = channel.Length > 0 ? channel : "(unknown)", ["youtubeDescription"] = string.IsNullOrWhiteSpace(ytDesc) ? "(none)" : ytDesc.Trim(),
            ["duration"] = $"{Clock(d.Duration)} ({d.Duration:0} s)", ["textFile"] = "text.zh.txt", ["textSource"] = d.TextSource, ["cueCount"] = d.Cues.Count.ToString(),
            ["credits"] = d.Credits.Count == 0 ? "none" : string.Join(" | ", d.Credits),
            ["subs"] = subs.Count == 0 ? "none" : string.Join(", ", subs),
            ["comments"] = naming.Count == 0 ? $"none ({allComments.Count} comment(s) stored, none names an actor)" : $"`comments.txt`, {naming.Count} item(s) from the {allComments.Count} stored comments (a comment naming an actor per line; a question for a name as \"Q:\" with its replies under it)",
        }));
        if (others.Count > 0 && step != "roster") prompt.AppendLine("- The same drama was also uploaded as: " + string.Join("; ", others.Select(o => $"{o!["upload"]} \"{o["youtubeTitle"]}\""))).AppendLine();
        prompt.AppendLine(pf.Text("rules")).AppendLine();
        }
        if (step != "roster")
        {
        prompt.AppendLine(pf.Fill("answer", new Dictionary<string, string> { ["answerFile"] = AnswerFile, ["upload"] = src.JobId }));
        TextFile.WriteAllText(Path.Combine(outDir, "prompt.md"), prompt.ToString());
        var example = new JsonObject
        {
            ["v"] = V, ["upload"] = src.JobId, ["source"] = "", ["facts"] = new JsonArray(new JsonObject { ["claim"] = "", ["times"] = new JsonArray("0:00:00") }),
            ["title"] = new JsonObject { ["en"] = "", ["zh"] = "" }, ["officialName"] = new JsonObject { ["zh"] = "", ["en"] = "" },
            ["description"] = new JsonObject { ["en"] = "" }, ["plotOutline"] = new JsonObject { ["en"] = "" },
            ["cast"] = new JsonArray(new JsonObject { ["role"] = "lead", ["cluster"] = null, ["character"] = new JsonObject { ["en"] = "", ["zh"] = "", ["alt"] = new JsonArray() }, ["actor"] = null, ["who"] = "" }),
            ["cues"] = null,
        };
        TextFile.WriteAllText(Path.Combine(outDir, "answer.example.json"), example.ToJsonString(Pretty));
        }
        var manifest = new JsonObject
        {
            ["v"] = V, ["kind"] = step == "roster" ? "roster-export" : "entry-export", ["step"] = step, ["upload"] = src.JobId, ["promptVersion"] = pf.Version, ["at"] = Protocol.NowUtc(),
            ["youtube"] = new JsonObject { ["title"] = ytTitle, ["channel"] = channel, ["url"] = (string?)yt?["url"] ?? $"https://www.youtube.com/watch?v={src.JobId}", ["uploadDate"] = (string?)yt?["uploadDate"], ["description"] = ytDesc },
            ["otherUploads"] = others, ["durationSeconds"] = Math.Round(d.Duration, 1), ["textSource"] = d.TextSource, ["cues"] = d.Cues.Count, ["ocrCues"] = ocrCues.Count, ["asrCues"] = asrCues.Count, ["hidden"] = new JsonArray((hide ?? []).Select(h => (JsonNode?)JsonValue.Create(h)).ToArray()), ["textChars"] = d.Cues.Sum(c => c.Text.Length), ["comments"] = allComments.Count, ["commentsNamingActors"] = naming.Count, ["subs"] = new JsonArray(subs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
            ["credits"] = new JsonArray(d.Credits.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
            ["clusters"] = new JsonArray(d.Clusters.Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["screenSeconds"] = Math.Round(c.ScreenSeconds, 1), ["first"] = Math.Round(c.FirstSeen, 1), ["masked"] = c.Masked, ["sheet"] = withImages && d.Sheets.ContainsKey(c.Id) ? $"images/sheet_{c.Id}.jpg" : null }).ToArray()),
            ["images"] = new JsonArray(pics.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
            ["files"] = new JsonArray((step == "roster" ? new[] { Roster.PromptFileName, "text.zh.txt", "cues.zh.json" } : new[] { "prompt.md", "text.zh.txt", "cues.zh.json", "answer.example.json" }).Concat(naming.Count > 0 ? ["comments.txt"] : []).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["answerFile"] = step == "roster" ? Roster.AnswerFile : AnswerFile,
        };
        TextFile.WriteAllText(Path.Combine(outDir, "manifest.json"), manifest.ToJsonString(Pretty));
        return manifest;
    }

    /// <summary>A job with some of its files hidden (a folder, or one file): the export then sees the upload as one that never had them, e.g. --hide ocr/subs.zh.vtt,subs: no burned-in subtitles and no uploader captions.</summary>
    public sealed class HidingJob(IJobSource inner, IReadOnlyCollection<string> hide) : IJobSource
    {
        public string JobId => inner.JobId;
        bool Hidden(string f) => hide.Any(h => f == h.TrimEnd('/') || f.StartsWith(h.TrimEnd('/') + "/", StringComparison.Ordinal));
        public Task<byte[]?> ReadAsync(string file, CancellationToken ct) => Hidden(file) ? Task.FromResult<byte[]?>(null) : inner.ReadAsync(file, ct);
        public async Task<IReadOnlyList<string>> ListAsync(string folder, CancellationToken ct) => Hidden(folder.TrimEnd('/')) ? [] : (await inner.ListAsync(folder, ct)).Where(f => !Hidden(f)).ToList();
    }

    /// <summary>What an answer would write: the upload row's properties, and the blobs (store-relative to the upload's folder) with their bytes.</summary>
    public sealed record Plan(string Upload, JsonObject Row, Dictionary<string, byte[]> Blobs, List<string> Notes);

    /// <summary>Checks an answer; every problem is named in one ArgumentException. <paramref name="duration"/> and <paramref name="clusters"/> come from the upload (0 / null: not checked).</summary>
    public static Plan Check(JsonObject a, string upload, double duration, IReadOnlyCollection<int>? clusters, string nowUtc)
    {
        var bad = new List<string>(); var notes = new List<string>();
        string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;
        if ((int?)a["v"] != V) bad.Add($"v must be {V}");
        if (S(a["upload"]) != upload) bad.Add($"upload must be \"{upload}\" (the answer says \"{S(a["upload"])}\")");
        string? te = S(a["title"]?["en"]), tz = S(a["title"]?["zh"]), ne = S(a["officialName"]?["en"]), nz = S(a["officialName"]?["zh"]), de = S(a["description"]?["en"]), po = S(a["plotOutline"]?["en"]), src = S(a["source"]);
        if (string.IsNullOrEmpty(te)) bad.Add("title.en is empty"); else if (te.Length > 120) bad.Add($"title.en is {te.Length} characters (at most 120)");
        if (HasHan(te)) bad.Add("title.en has Chinese characters");
        if (tz != null && tz.Length > 80) bad.Add($"title.zh is {tz.Length} characters (at most 80)");
        if (string.IsNullOrEmpty(de)) bad.Add("description.en is empty"); else if (de.Length > 1500) bad.Add($"description.en is {de.Length} characters (at most 1,500)");
        if (HasHan(de)) bad.Add("description.en has Chinese characters");
        if (po != null && HasHan(po)) bad.Add("plotOutline.en has Chinese characters");
        if (string.IsNullOrEmpty(src)) bad.Add("source is empty (say who wrote the answer)");
        var leads = new JsonArray();
        if ((a["cast"] ?? a["leads"]) is JsonArray la)   // owner 2026-12-02: the section is "cast" (an answer written as "leads" is still read)
            foreach (var (l, i) in la.Select((x, i) => (x as JsonObject, i)))
            {
                if (l == null) { bad.Add($"cast[{i}] is not an object"); continue; }
                var role = RoleLabels.Normalize(S(l["role"])) ?? ""; if (!Roles.Contains(role)) bad.Add($"cast[{i}].role \"{role}\" is not one of {string.Join(", ", Roles)}");
                int? cl = l["cluster"] is JsonValue cv && cv.TryGetValue<int>(out var ci) ? ci : null;
                if (cl != null && clusters != null && !clusters.Contains(cl.Value)) bad.Add($"cast[{i}].cluster {cl} is not one of the upload's clusters ({string.Join(", ", clusters)})");
                var ce = S(l["character"]?["en"]); if (string.IsNullOrEmpty(ce)) bad.Add($"cast[{i}].character.en is empty");
                var speaks = new JsonArray();
                if (l["speaks"] is JsonArray sa) foreach (var x in sa) { if (SpeakerFaces.Seconds(x) is { } sec) speaks.Add(Math.Round(sec, 1)); else bad.Add($"cast[{i}].speaks has \"{x}\": not a time"); }
                leads.Add(new JsonObject { ["role"] = role, ["cluster"] = cl, ["character"] = new JsonObject { ["en"] = ce, ["zh"] = S(l["character"]?["zh"]), ["alt"] = new JsonArray(((l["character"]?["alt"] as JsonArray) ?? []).Select(S).Where(x => !string.IsNullOrEmpty(x)).Distinct().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) }, ["actor"] = S(l["actor"]), ["who"] = S(l["who"]), ["speaks"] = speaks });
            }
        else bad.Add("cast is missing");
        if (!leads.Any(l => RoleLabels.IsLead((string?)l!["role"]))) bad.Add("cast has no lead");
        var row = new JsonObject
        {
            ["entryTitle"] = te, ["entryTitleZh"] = tz ?? "", ["entryName"] = ne ?? "", ["entryNameZh"] = nz ?? "", ["entryDescription"] = de,
            ["entryCast"] = leads.ToJsonString(), ["entrySource"] = src, ["entryAt"] = nowUtc, ["entryVersion"] = V,
        };
        var blobs = new Dictionary<string, byte[]>();
        if (string.IsNullOrEmpty(po)) notes.Add("no plot outline");
        else if (po.Length <= TableTextMax) { row["entryPlotOutline"] = po; row["entryPlotBlob"] = ""; }
        else { blobs["entry/plot.en.txt"] = Encoding.UTF8.GetBytes(po); row["entryPlotOutline"] = ""; row["entryPlotBlob"] = "entry/plot.en.txt"; notes.Add($"plot outline is {po.Length} characters: it goes to the blob entry/plot.en.txt"); }
        if (a["cues"] is JsonArray cues && cues.Count > 0)
        {
            var clean = new JsonArray(); double last = -1;
            foreach (var (c, i) in cues.Select((x, i) => (x as JsonObject, i)))
            {
                double? s = (double?)c?["start"], e = (double?)c?["end"]; var en = S(c?["en"]);
                if (s == null || e == null || e <= s || s < 0) { bad.Add($"cues[{i}]: start and end must be numbers with end after start"); continue; }
                if (duration > 0 && e > duration + 5) { bad.Add($"cues[{i}] ends at {e:0.0} s, after the upload ({duration:0} s)"); continue; }
                if (string.IsNullOrEmpty(en)) { bad.Add($"cues[{i}].en is empty"); continue; }
                if (s < last) bad.Add($"cues[{i}] starts before the cue before it");
                last = s.Value; clean.Add(new JsonObject { ["start"] = s, ["end"] = e, ["en"] = en });
                if (bad.Count > 20) break;
            }
            blobs["entry/cues.en.json"] = Encoding.UTF8.GetBytes(clean.ToJsonString()); row["entryCuesBlob"] = "entry/cues.en.json";
            notes.Add($"{clean.Count} English cue(s) go to the blob entry/cues.en.json");
        }
        if (bad.Count > 0) throw new ArgumentException("the answer is not usable:\n- " + string.Join("\n- ", bad));
        return new Plan(upload, row, blobs, notes);
    }

    /// <summary>
    /// 0.13.138 the entry from the pipeline's step outputs in an export folder (owner, 2026-12-02: "Yes, do it": the cross-step checks folded into the entry write): roster.checked.json,
    /// faces/checked.json, story/checked.json, summary/checked.json and cast/checked.json. The row: the titles, the official name, the description, the plot outline (a blob when too long),
    /// the cast (role, villain, actor, character {en, zh, alt}, who, the faces the faces step paired; no portrait: the site takes cast/portrait_<face>.jpg, the cast stage's pick from the face detection, owner 2026-12-02 "Drop it"), the claims as a blob, entryVersion 2.
    /// Refused (the list of reasons) when a step's output is missing, the plot outline is still over its hard limit, a lead has no face, or the description does not name the female lead.
    /// </summary>
    public static (Plan? Plan, List<string> Bad) FromSteps(string dir, string upload, string nowUtc, List<JsonObject>? problems = null)
    {
        var bad = new List<string>(); var notes = new List<string>();
        // 0.13.171 problems mode (briefs/describe-stage-problems-repair.md): with a problems list a content finding becomes a row there and the entry is still built; a missing step output still refuses
        void Find(string text, string step, string field, string check, string? c, params string[] allow) { if (problems == null) bad.Add(text); else problems.Add(DescribeProblems.Row("check:" + check, step, field, text, c, allow)); }
        JsonObject? Read(string rel) { var f = Path.Combine(dir, rel); if (!File.Exists(f)) { bad.Add($"{rel} is missing (run that step and its check)"); return null; } return JsonNode.Parse(File.ReadAllText(f)) as JsonObject; }
        var roster = Read(Roster.CheckedFile); var faces = Read(Path.Combine("faces", "checked.json")); var story = Read(Path.Combine(Story.Folder, "checked.json"));
        var summary = Read(Path.Combine(Summary.Folder, "checked.json")); var cast = Read(Path.Combine(Cast.Folder, "checked.json"));
        if (bad.Count > 0) return (null, bad);
        var chars = ((JsonArray)roster!["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => c);
        string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : null;
        string? te = S(summary!["title"]?["en"]), tz = S(summary["title"]?["zh"]), ne = S(summary["officialName"]?["en"]), nz = S(summary["officialName"]?["zh"]), de = S(summary["description"]?["en"]), po = S(summary["plotOutline"]?["en"]);
        if (string.IsNullOrEmpty(te)) Find("summary: no title.en", "description", "title.en", "no-title", null, "title.en");
        if (string.IsNullOrEmpty(de)) Find("summary: no description", "description", "description", "no-description", null, "description");
        if (string.IsNullOrEmpty(po)) Find("summary: no plot outline", "plot", "plotOutline", "no-plot", null, "plotOutline");
        if ((bool?)summary["stats"]?["needsShortening"] == true) Find("summary: the plot outline is still over its hard limit (shorten it, then summary-check --plot <the shorter one>)", "plot", "plotOutline", "plot-long", null, "plotOutline");
        var castOut = new JsonArray(); var castIds = new List<string>();
        foreach (var c in ((JsonArray?)cast!["cast"] ?? []).OfType<JsonObject>())
        {
            var id = (string)c["c"]!; JsonObject? ch;
              if (!chars.TryGetValue(id, out ch))
              {   // the cast step wrote a NAME where a roster id belongs (543 entries, Dec 12-15): map it by name (en, zh, alt; folded); with no match keep the row under a fresh cN id, never lose it
                  if (Cast.ResolveByName(chars, id) is { } mapped) { ch = chars[mapped]; notes.Add($"cast: \"{id}\" is a character name, not a roster id: mapped to {mapped}"); id = mapped; }
                  else
                  {
                      var fresh = "c" + (chars.Keys.Select(k => int.TryParse(k.AsSpan(1), out var kn) ? kn : 0).DefaultIfEmpty(0).Max() + 1);
                      ch = new JsonObject { ["id"] = fresh, ["en"] = id, ["zh"] = null, ["alt"] = new JsonArray() }; chars[fresh] = ch;
                      Find($"cast: {id} is not in the roster: kept as {fresh}", "cast", "cast", "cast-roster", fresh); id = fresh;
                  }
              }
            if ((string?)c["role"] == Cast.Extra) continue;   // X1: an extra (by repair) stays in the roster and claims, not in the entry's cast list
            var fs = ((JsonArray?)c["faces"] ?? []).Select(f => (int)f!).ToList();
            castIds.Add(id);
            castOut.Add(new JsonObject
            {
                ["role"] = (string?)c["role"], ["villain"] = (bool?)c["villain"] ?? false, ["actor"] = Cast.RealActor((string?)c["actor"]), ["actorEn"] = Cast.RealActor((string?)c["actorEn"]), ["who"] = (string?)c["who"],
                ["character"] = new JsonObject { ["en"] = Cast.TitleCase((string?)ch["en"]), ["zh"] = (string?)ch["zh"], ["alt"] = new JsonArray(((JsonArray?)ch["alt"] ?? []).Select(a => (JsonNode?)(a is JsonValue av && av.TryGetValue<string>(out var asx) ? Cast.TitleCase(asx) : a?.DeepClone())).ToArray()) },
                ["cluster"] = fs.Count > 0 ? fs[0] : null, ["faces"] = new JsonArray(fs.Select(f => (JsonNode?)f).ToArray()),
            });
        }
        // across the steps: at least one lead, each lead with a face; the description names the female lead
        {
            var leads = castOut.OfType<JsonObject>().Where(x => RoleLabels.IsLead((string?)x["role"])).ToList();
            if (leads.Count == 0) Find("cast: no lead", "cast", "cast.role", "no-lead", null, "cast.role");   // a drama may have no lead at all (cast-2)
            foreach (var l in leads) if (l["cluster"] == null) Find($"cast: the lead {l["character"]?["en"]} has no face (the faces step paired none with them)", "cast", "cast.face", "lead-face", castIds[castOut.IndexOf(l)], "cast.face");
        }
        var fl = castOut.OfType<JsonObject>().FirstOrDefault(x => RoleLabels.IsLead((string?)x["role"]));   // the first lead in roster order
        if (fl != null && de != null && (string?)fl["character"]?["en"] is { Length: > 0 } fn && !de.Contains(fn, StringComparison.OrdinalIgnoreCase)) Find($"description: does not name the lead {fn}", "description", "description", "fl-named", null, "description");
        var claims = (JsonArray?)story!["claims"] ?? [];
        if (claims.Count == 0) Find("story: no claims", "story", "claims", "no-claims", null);
        if (problems != null) problems.AddRange(RosterChecks(castOut, castIds, claims));
        po ??= "";
        if (bad.Count > 0) return (null, bad);
        var row = new JsonObject
        {
            ["entryTitle"] = te ?? "", ["entryTitleZh"] = tz ?? "", ["entryName"] = ne ?? "", ["entryNameZh"] = nz ?? "", ["entryDescription"] = de ?? "", ["entryCast"] = castOut.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            ["entryCuesBlob"] = "", ["entryClaimsBlob"] = "entry/claims.en.json", ["entryAt"] = nowUtc, ["entryVersion"] = 2,
            ["entrySource"] = V2Source(),
        };
        var blobs = new Dictionary<string, byte[]> { ["entry/claims.en.json"] = Encoding.UTF8.GetBytes(new JsonObject { ["v"] = 1, ["claims"] = claims.DeepClone() }.ToJsonString()) };
        if (po!.Length <= TableTextMax) { row["entryPlotOutline"] = po; row["entryPlotBlob"] = ""; }
        else { blobs["entry/plot.en.txt"] = Encoding.UTF8.GetBytes(po); row["entryPlotOutline"] = ""; row["entryPlotBlob"] = "entry/plot.en.txt"; notes.Add($"plot outline is {po.Length} characters: it goes to the blob entry/plot.en.txt"); }
        notes.Add($"{castOut.Count} cast member(s), {claims.Count} claim(s) to the blob entry/claims.en.json");
        return (new Plan(upload, row, blobs, notes), bad);
    }

    /// <summary>
    /// 0.13.172 D5 (problems mode only; code, no model call): two cast with the same lead role; no male lead or no female lead (may stand: some dramas have none); two cast sharing a face;
    /// two cast whose Chinese names are equal or one is the other's alias; a cast member no claim names. Each row carries both ids (c and other) for the repair call, which may answer "same".
    /// </summary>
    public static List<JsonObject> RosterChecks(JsonArray castOut, IReadOnlyList<string> ids, JsonArray claims)
    {
        var rows = new List<JsonObject>(); var cs = castOut.OfType<JsonObject>().ToList();
        static string Sx(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        JsonObject R(string check, string field, string what, string c, string? other, params string[] allow)
        { var r = DescribeProblems.Row("check:" + check, "cast", field, what, c, allow); if (other != null) r["other"] = other; return r; }
        string Name(int i) => $"{ids[i]} {Sx(cs[i]["character"]?["en"])}";
        {   // ungendered roles (2026-12-21): a drama has one or two leads; none or more than two is a problem
            var ix = Enumerable.Range(0, cs.Count).Where(i => RoleLabels.IsLead(Sx(cs[i]["role"]))).ToList();
            if (ix.Count == 0) rows.Add(R("no-lead", "cast.role", "cast: no lead (some dramas have none: say so, or give the role to the character who is)", "", null, "cast.role"));
            for (int k = 2; k < ix.Count; k++) rows.Add(R("many-lead", "cast.role", $"cast: {ix.Count} leads, {Name(ix[0])}, {Name(ix[1])} and {Name(ix[k])} (a drama has one or two leads: the same person under two names, or one is not a lead)", ids[ix[k]], ids[ix[0]], "cast.role", "cast.same"));
        }
        for (int i = 0; i < cs.Count; i++)
            for (int j = i + 1; j < cs.Count; j++)
            {
                var fi = (cs[i]["faces"] as JsonArray ?? []).Select(x => x?.ToString()).ToHashSet(); var fj = (cs[j]["faces"] as JsonArray ?? []).Select(x => x?.ToString());
                var shared = fj.Where(fi.Contains).ToList();
                if (shared.Count > 0) rows.Add(R("shared-face", "cast.face", $"cast: {Name(i)} and {Name(j)} share face {string.Join(", ", shared)}", ids[j], ids[i], "cast.face", "cast.same"));
                string zi = Sx(cs[i]["character"]?["zh"]), zj = Sx(cs[j]["character"]?["zh"]);
                var ai = (cs[i]["character"]?["alt"] as JsonArray ?? []).Select(Sx).Append(Sx(cs[i]["character"]?["en"])).Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var aj = (cs[j]["character"]?["alt"] as JsonArray ?? []).Select(Sx).Append(Sx(cs[j]["character"]?["en"])).Where(x => x.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool same = zi.Length > 0 && zi == zj || zi.Length > 0 && aj.Contains(zi) || zj.Length > 0 && ai.Contains(zj)
                    || ai.Contains(Sx(cs[j]["character"]?["en"])) && Sx(cs[j]["character"]?["en"]).Length > 0 || aj.Contains(Sx(cs[i]["character"]?["en"])) && Sx(cs[i]["character"]?["en"]).Length > 0;
                if (same) rows.Add(R("same-name", "cast.same", $"cast: {Name(i)} ({zi}) and {Name(j)} ({zj}) have the same name or one is the other's alias", ids[j], ids[i], "cast.same"));
            }
        var text = string.Join("\n", claims.Select(c => Sx(c?["claim"])));
        for (int i = 0; i < cs.Count; i++)
        {
            var names = (cs[i]["character"]?["alt"] as JsonArray ?? []).Select(Sx).Append(Sx(cs[i]["character"]?["en"])).Append(Sx(cs[i]["character"]?["zh"])).Where(x => x.Length > 1);
            if (!names.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase)))
                rows.Add(R("unnamed-in-claims", "cast", $"cast: no claim names {Name(i)} (an extra, a group, or listed twice under another name)", ids[i], null, "cast.role", "cast.same"));
        }
        return rows;
    }

    /// <summary>The upload row properties ingest v3 adds to v2's (designs/describe-store-and-stage.md in drama-index).</summary>
    public static readonly string[] UploadFieldsV3 = ["entryTags", "entryTagsOther", "entryPeriod", "entryFaces", "entryVerdict", "entryCritic", "entryWakesAs", "entryProblems"];

    /// <summary>Ingest v3 (2026-12-08, describe-fixes item 6): the drama row to merge (partition <c>drama</c>, RowKey = the drama's first upload) and the portraits to copy, beside the upload plan.</summary>
    public sealed record PlanV3(Plan Upload, string DramaKey, JsonObject DramaRow, List<string> Portraits);

    /// <summary>
    /// Ingest v3 from an entry folder: <c>review/corrections.json</c> "after" is applied first (title, description, plot, cast, face pairings, period, tags), then the v2 entry is built
    /// (<see cref="FromSteps"/>, same checks), then the v3 properties: <c>entryTags</c> [{tag, level central|minor, why}], <c>entryTagsOther</c> [{en, zh}], <c>entryPeriod</c>,
    /// <c>entryFaces</c> [{face, c, confidence}], <c>entryVerdict</c> (frames, height, Chinese text, from the gate and the faces step), <c>entryCritic</c> (the critic's decision), entryVersion 3.
    /// Refused unless every step finished: a drama the gate stopped, a critic marked for escalation or with no answer, or a missing step output is not ingested.
    /// The folder is never changed: the corrections are applied to a copy in <paramref name="work"/>.
    /// </summary>
    public static (PlanV3? Plan, List<string> Bad) FromStepsV3(string dir, string upload, string nowUtc, string work, string? dramaKey = null, List<JsonObject>? problems = null)
    {
        var bad = new List<string>();
        JsonObject? Opt(string rel) { var f = Path.Combine(dir, rel); try { return File.Exists(f) ? JsonNode.Parse(File.ReadAllText(f)) as JsonObject : null; } catch (JsonException) { bad.Add($"{rel} is not JSON"); return null; } }
        var gate = Opt("gate.json");
        if (gate == null) bad.Add("gate.json is missing (run describe gate)");
        else if ((bool?)gate["pass"] != true) bad.Add("gated: " + string.Join("; ", ((JsonArray?)gate["reasons"] ?? []).Select(x => (string?)x)));
        var critic = Opt(Path.Combine("critic", "decision.json"));
        if (problems != null) { if (critic != null && (string?)critic["decision"] is { } cd && cd != "off") problems.AddRange(DescribeProblems.FromCritic(critic)); }   // 0.13.171: the critic only adds rows
        else if (critic == null) bad.Add("critic/decision.json is missing (run the critic step)");
        else if ((string?)critic["decision"] != "pass") bad.Add($"critic: {(string?)critic["decision"]} ({critic["high"]} high; steps {string.Join(", ", ((JsonArray?)critic["steps"] ?? []).Select(x => (string?)x))})");
        var review = Opt(Path.Combine("review", "corrections.json"));
        if (review == null) bad.Add("review/corrections.json is missing (run the review step)");
        var tagsAns = Opt(Path.Combine("tags", "reply.txt"));
        if (bad.Count > 0) return (null, bad);
        // the copy with the corrections applied: the v2 checks then read the corrected outputs
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        foreach (var rel in new[] { Roster.CheckedFile, Path.Combine("faces", "checked.json"), Path.Combine(Story.Folder, "checked.json"), Path.Combine(Summary.Folder, "checked.json"), Path.Combine(Cast.Folder, "checked.json") })
        {
            var f = Path.Combine(dir, rel); if (!File.Exists(f)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, rel))!); File.Copy(f, Path.Combine(work, rel));
        }
        var after = review!["after"] as JsonObject ?? new JsonObject();
        void Put(string rel, JsonNode node) { var f = Path.Combine(work, rel); Directory.CreateDirectory(Path.GetDirectoryName(f)!); TextFile.WriteAllText(f, node.ToJsonString(Pretty)); }
        if (after["summary"] is JsonObject su)
        {
            var old = File.Exists(Path.Combine(work, Summary.Folder, "checked.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(work, Summary.Folder, "checked.json"))) as JsonObject : null;
            var merged = old ?? new JsonObject(); foreach (var (k, v) in su) merged[k] = v?.DeepClone();
            Put(Path.Combine(Summary.Folder, "checked.json"), merged);
        }
        if (after["cast"] is JsonNode ca) Put(Path.Combine(Cast.Folder, "checked.json"), ca is JsonArray arr ? new JsonObject { ["v"] = 1, ["cast"] = arr.DeepClone() } : ca.DeepClone());
        if (after["faces"] is JsonNode fa) Put(Path.Combine("faces", "checked.json"), fa is JsonArray far ? new JsonObject { ["v"] = 1, ["faces"] = far.DeepClone() } : fa.DeepClone());
        var (p2, bad2) = FromSteps(work, upload, nowUtc, problems);
        if (p2 == null) return (null, bad2);
        // tags: the review's after.tags, else the tags step's answer; only ids with a why
        var tg = after["tags"] as JsonObject ?? tagsAns;
        if (tg == null) return (null, ["tags: no answer (tags/reply.txt) and no review tags"]);
        // 0.13.175 T1 no-tags: no list tag even after the retry: a row the repair call can settle (allowed field: tags)
        if (problems != null && !Windowed.HasListTags(tg)) problems.Add(DescribeProblems.Row("check:no-tags", "tags", "tags", "the tags answer has no tag from the list (tropes is empty)", null, ["tags"]));
        var tags = new JsonArray();
        foreach (var t in ((JsonArray?)tg["tropes"] ?? []).OfType<JsonObject>())
        {
            var why = (string?)t["why"]; if ((string?)t["id"] is not { Length: > 0 } id || string.IsNullOrWhiteSpace(why) || why.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 4) continue;
            tags.Add(new JsonObject { ["tag"] = id, ["level"] = (string?)t["weight"] == "central" ? "central" : "minor", ["why"] = why });
        }
        var other = new JsonArray(((JsonArray?)tg["other"] ?? []).OfType<JsonObject>().Where(o => !string.IsNullOrWhiteSpace((string?)o["en"])).Select(o => (JsonNode)new JsonObject { ["en"] = (string?)o["en"], ["zh"] = (string?)o["zh"] ?? "" }).ToArray());
        var period = tg["period"] as JsonObject ?? after["period"] as JsonObject;
        // "wakes as" (tags-5/6): {roles (one or two, the stronger first), why, times} or none; an old answer with one "role" is still read; the review may correct it like a tag
        static List<string> Roles(JsonObject w) => (w["roles"] is JsonArray ra ? ra.Select(x => (string?)x) : [(string?)w["role"]]).Select(x => x?.Trim().ToLowerInvariant()).OfType<string>().Where(x => x.Length > 0).Distinct().Take(2).ToList();
        var wakes = tg["wakesAs"] is JsonObject wk && Roles(wk) is { Count: > 0 } wroles && !string.IsNullOrWhiteSpace((string?)wk["why"])
            ? new JsonObject { ["roles"] = new JsonArray(wroles.Select(x => (JsonNode?)x).ToArray()), ["why"] = ((string?)wk["why"])!.Trim(), ["times"] = wk["times"]?.DeepClone() ?? new JsonArray() } : null;
        var faces = JsonNode.Parse(File.ReadAllText(Path.Combine(work, "faces", "checked.json")))?["faces"] as JsonArray ?? [];
        var entryFaces = new JsonArray(faces.OfType<JsonObject>().Where(f => (string?)f["c"] is { Length: > 0 } c && c != "?").Select(f => (JsonNode)new JsonObject { ["face"] = (int?)f["face"], ["c"] = (string?)f["c"], ["confidence"] = (string?)f["sure"], ["looks"] = f["looks"]?.DeepClone(), ["mixed"] = f["mixed"]?.DeepClone(), ["portrait"] = PortraitOf(f), ["unfit"] = f["unfit"]?.DeepClone() }).ToArray());
        var verdict = new JsonObject { ["lastLineSeconds"] = gate!["lastLineSeconds"]?.DeepClone(), ["durationSeconds"] = gate["durationSeconds"]?.DeepClone(), ["notes"] = gate["notes"]?.DeepClone(),
            ["facesSeen"] = faces.OfType<JsonObject>().Sum(f => (int?)f["seen"] ?? 0), ["facesNamed"] = entryFaces.Count };
        var o = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var row = p2.Row;
        row["entryTags"] = tags.ToJsonString(o); row["entryTagsOther"] = other.ToJsonString(o); row["entryPeriod"] = period?.ToJsonString(o) ?? ""; row["entryWakesAs"] = wakes?.ToJsonString(o) ?? "";
        row["entryFaces"] = entryFaces.ToJsonString(o); row["entryVerdict"] = verdict.ToJsonString(o);
        row["entryCritic"] = new JsonObject { ["decision"] = (string?)critic?["decision"] ?? "off", ["high"] = critic?["high"]?.DeepClone(), ["medium"] = critic?["medium"]?.DeepClone() }.ToJsonString(o);
        row["entryVersion"] = EntryVersion; row["entrySource"] = (string?)row["entrySource"] + DramaSourceTail;
        p2.Notes.Add($"v3: {tags.Count} tag(s) ({tags.Count(t => (string?)t!["level"] == "central")} central), {other.Count} other, period {(string?)period?["period"] ?? "none"}, wakes as {(wakes == null ? "none" : string.Join(" + ", ((JsonArray)wakes["roles"]!).Select(x => (string?)x)))}, {entryFaces.Count} named face(s); {((JsonArray?)review["corrections"] ?? []).Count} review correction(s) applied");
        // 0.13.174: the faces call's pick wins (cast/cand_hs_<face>_<k>.jpg, referenced in place); else the cast step's cast/portrait_<face>.jpg as before
        var picked = faces.OfType<JsonObject>().Where(f => f["face"] is JsonValue && PortraitOf(f) is JsonObject).ToDictionary(f => (int)f["face"]!, f => (string)PortraitOf(f)!["headShot"]!);
        var portraits = JsonNode.Parse((string)row["entryCast"]!)!.AsArray().OfType<JsonObject>().SelectMany(c => ((JsonArray?)c["faces"] ?? []).Select(x => (int?)x)).OfType<int>().Distinct()
            .Select(f => picked.TryGetValue(f, out var hs) ? hs : $"cast/portrait_{f}.jpg").ToList();
        var key = dramaKey ?? upload;
        var drama = new JsonObject { ["describedUpload"] = upload, ["exemplar"] = upload, ["describedAt"] = nowUtc, ["entryVersion"] = EntryVersion, ["entrySource"] = (string?)row["entrySource"] };   // 0.13.174: the group's entry version (the skip check reads it)
        return (new PlanV3(p2, key, drama, portraits), []);
    }

    /// <summary>0.13.174: a face row's portrait pick as the entry carries it: {k, headShot: cast/cand_hs_&lt;face&gt;_&lt;k&gt;.jpg, still: cast/cand_&lt;face&gt;_&lt;k&gt;.jpg}; null when none (the site then takes cast/portrait_&lt;face&gt;.jpg).</summary>
    public static JsonObject? PortraitOf(JsonObject f) =>
        f["portrait"] is JsonValue pv && pv.TryGetValue<int>(out var k) && f["face"] is JsonValue fv && fv.TryGetValue<int>(out var face)
            ? new JsonObject { ["k"] = k, ["headShot"] = $"cast/cand_hs_{face}_{k}.jpg", ["still"] = $"cast/cand_{face}_{k}.jpg" } : null;

    /// <summary>
    /// The face of each cast member from its speaking times (<see cref="SpeakerFaces.Assign"/>): a cast member with no cluster from the answer gets the matched one, with the evidence as <c>face</c>
    /// {confidence, lines, share, base, second} and its portrait (the cast step's own pick, by code: the best unmasked face of the cluster) as <c>portrait</c>. Returns one line per cast member.
    /// </summary>
    public static List<string> ApplyFaces(Plan p, IReadOnlyList<SpeakerFaces.Line> track, IReadOnlyList<SpeakerFaces.Face> faces)
    {
        var leads = JsonNode.Parse((string)p.Row["entryCast"]!)!.AsArray(); var lines = new List<string>();
        var speaks = new Dictionary<string, IReadOnlyList<double>>();
        for (int i = 0; i < leads.Count; i++) if (leads[i]!["cluster"] == null) speaks[i.ToString()] = ((leads[i]!["speaks"] as JsonArray) ?? []).Select(x => (double)x!).ToList();
        var m = SpeakerFaces.Assign(speaks, track, faces);
        for (int i = 0; i < leads.Count; i++)
        {
            var l = (JsonObject)leads[i]!; string who = $"{l["role"]} {l["character"]?["en"]}";
            if (!m.TryGetValue(i.ToString(), out var r)) { lines.Add($"{who}: cluster {l["cluster"]} (given in the answer)"); continue; }
            l["face"] = new JsonObject { ["confidence"] = r.Confidence, ["lines"] = r.Lines, ["share"] = r.Share, ["base"] = r.Base, ["second"] = r.Second };
            if (r.Cluster is { } c) { l["cluster"] = c; l["portrait"] = $"cast/portrait_{c}.jpg"; }
            lines.Add($"{who}: {(r.Cluster is { } cc ? $"cluster {cc} ({r.Confidence}: on screen in {r.Share:P0} of {r.Lines} of its lines with a face, {r.Base:P0} of all lines, next cluster's lift {r.Second:P0})" : $"no face ({r.Lines} of its lines had a face on screen)")}");
        }
        p.Row["entryCast"] = leads.ToJsonString();
        return lines;
    }

    /// <summary>Writes a plan: the blobs first (under the upload's folder), then one merge of the upload row. Returns the requests made.</summary>
    public static async Task<int> WriteAsync(IStore store, Paths paths, IMediaTable table, Plan p, CancellationToken ct, Func<CancellationToken, Task>? pace = null)
    {
        int n = 0;
        foreach (var (name, bytes) in p.Blobs) { if (pace != null) await pace(ct); await store.PutAsync(paths.Video(p.Upload, name), bytes, null, null, false, ct, name.EndsWith(".json") ? "application/json" : name.EndsWith(".jpg") ? "image/jpeg" : "text/plain; charset=utf-8"); n++; }
        if (pace != null) await pace(ct);
        await table.MergeAsync("upload", p.Upload, p.Row, ct); n++;
        return n;
    }

    /// <summary>0.13.170: writes a v3 plan: the upload plan (blobs, upload row), then one merge of the drama row. The portraits are already under videos/&lt;upload&gt;/ (no copy). Returns the requests made.</summary>
    public static async Task<int> WriteV3Async(IStore store, Paths paths, IMediaTable table, PlanV3 p, CancellationToken ct) => (await WriteV3CountedAsync(store, paths, table, p, ct)).Total;

    /// <summary>0.13.170: the store requests of one v3 entry write, by kind. Portraits are referenced in place (videos/&lt;upload&gt;/cast/portrait_&lt;face&gt;.jpg, written by the cast step): 0 copies.</summary>
    public sealed record WriteOps(int Blobs, int UploadMerge, int DramaMerge, int Portraits)
    {
        public int Total => Blobs + UploadMerge + DramaMerge + Portraits;
        public override string ToString() => $"{Total} write request(s): {Blobs} entry blob(s), {UploadMerge} upload-row merge, {DramaMerge} drama-row merge, {Portraits} portrait copies";
    }

    public static async Task<WriteOps> WriteV3CountedAsync(IStore store, Paths paths, IMediaTable table, PlanV3 p, CancellationToken ct, Func<CancellationToken, Task>? pace = null)
    {
        int n = await WriteAsync(store, paths, table, p.Upload, ct, pace);   // the blobs, then the upload row, then the drama row LAST: a failed write never leaves a row that points at missing blobs
        if (pace != null) await pace(ct);
        await table.MergeAsync(DramaPartition, p.DramaKey, p.DramaRow, ct);
        return new WriteOps(n - 1, 1, 1, 0);
    }
}
