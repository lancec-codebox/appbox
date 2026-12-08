using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.138 step 0 of the entry pipeline (owner, 2026-12-02: "Let's just build the pipeline step by step"; design: drama-index designs/entry-pipeline.md): the roster, every character of one drama
/// with every name the text uses for them, and the premise in one line. <c>describe export --step roster</c> builds the whole prompt (owner: "construct the full prompt programmatically and have the
/// model just emit the result"): the evidence inline, the uploader's lines beside ours by time, and words that look like names found here, so a small model (owner: Haiku, not Sonnet) only has to judge.
/// The model's reply is checked by <see cref="Check"/> against the folder's own text (no store read); the check also removes what later steps must not get (forms of address said to many people,
/// other names the uploader's lines never use) and counts how often each character is named, for a person's review.
/// </summary>
public static class Roster
{
    public const string AnswerFile = "roster.json", PromptFileName = "roster.prompt.md", CheckedFile = "roster.checked.json";

    /// <summary>Words said to many people, or whose meaning depends on who speaks: never an alias (a speaker label from them would be wrong). From the first answers on 8FIX2oCdyEY.</summary>
    public static readonly HashSet<string> AddressWords = [
        "爸", "爸爸", "妈", "妈妈", "爹", "娘", "哥", "哥哥", "姐", "姐姐", "弟弟", "妹妹", "老公", "老婆", "老板", "老大", "阿姨", "叔叔", "伯伯", "伯母", "先生", "小姐", "太太", "夫人",
        "少爷", "老爷", "老爷子", "老头子", "大哥", "大姐", "宝贝", "宝宝", "亲爱的", "继母", "后妈", "姐夫", "嫂子", "堂妹", "堂姐", "表妹", "表姐", "表哥", "表弟", "表姨", "姑姑", "舅舅", "爷爷", "奶奶",
        "大伯", "大伯母", "伯父", "女儿", "儿子", "侄女", "侄子", "boss", "兄弟", "美女", "帅哥", "小可爱",
    ];

    /// <summary>A title or its translation is not another name (roster-2 on 8FIX2oCdyEY: "Miss Chu", "Young Master Fu", "Mrs. Fu", "Old Mr. Fu").</summary>
    /// <summary>A Chinese title rather than a name (少夫人, 江小姐, 王总, 王局长, 系统): REPORT-1 stopped dramas share these.</summary>
    static readonly Regex ZhTitle = new(@"^(?:.?(?:总|总裁|董事长|经理|局长|队长|老板|老师|医生|小姐|夫人|少夫人|太太|先生|少爷|大小姐|公子|姑娘|王爷|皇上|太后|娘娘|爷|哥|姐)|系统|少夫人|夫人|大小姐|皇上|太后)$", RegexOptions.Compiled);
    static readonly Regex TitleWord = new(@"\b(?:Miss|Mr|Mrs|Ms|Master|Young|Old|Madam|Madame|Sir|Boss|Uncle|Aunt|Auntie|Grandpa|Grandma|Brother|Sister|President|CEO|Dr|Doctor|Secretary|Lady|Lord|Manager|Director|Chairman)\b\.?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static JsonObject Example(string upload) => new()
    {
        ["v"] = Entry.V, ["upload"] = upload, ["source"] = "",
        ["premise"] = new JsonObject { ["en"] = "", ["times"] = new JsonArray("0:00:00") },
        ["characters"] = new JsonArray(new JsonObject { ["id"] = "c1", ["zh"] = "", ["en"] = "", ["alt"] = new JsonArray(), ["aliases"] = new JsonArray(new JsonObject { ["zh"] = "", ["kind"] = "name" }), ["who"] = "", ["times"] = new JsonArray("0:00:00") }),
        ["faces"] = new JsonArray(new JsonObject { ["face"] = 0, ["c"] = "c1", ["times"] = new JsonArray("0:00:00"), ["sure"] = "high" }),
    };

    static string Clock(double s) { int t = (int)Math.Max(0, s); return $"{t / 3600}:{t / 60 % 60:D2}:{t % 60:D2}"; }
    static string One(string t) => Regex.Replace(t, @"\s+", " ").Trim();

    /// <summary>
    /// The lines: ours, each with the uploader's lines whose middle falls inside it (±0.5 s) beside it; an uploader line that falls beside none of ours gets a row of its own at its time.
    /// Columns: our Chinese, then one per uploader track. A track that is shifted (designs: misaligned subtitles) pairs wrongly here; the roster only needs the names, and the chunk step aligns first.
    /// </summary>
    /// <param name="heard">Per line of ours: true when it came from speech recognition (marked "~"); null when all of them did (nothing to tell apart).</param>
    /// <param name="faces">The sampled moments with faces (roster-7): each becomes its own row `[h:mm:ss] (faces 3, 9)` in time order.</param>
    public static List<string> Rows(IReadOnlyList<ShapeCue> ours, IReadOnlyList<(string Lang, IReadOnlyList<ShapeCue> Cues)> tracks, bool[]? heard = null, IReadOnlyList<(double T, List<int> Clusters)>? faces = null)
    {
        var rows = new List<(double T, int Order, string[] Cols)>(); var n = 1 + tracks.Count; int order = 0;
        // each uploader line goes beside the one of our lines its middle falls inside, else the nearest within 0.5 s (8FIX2oCdyEY: two English lines landed on one line when matched the other way round)
        var beside = ours.Select(_ => new List<string>[tracks.Count]).ToArray();
        var alone = new List<(double T, int K, string Text)>();
        for (int k = 0; k < tracks.Count; k++)
            foreach (var u in tracks[k].Cues)
            {
                var mid = (u.Start + u.End) / 2; int best = -1; double bestD = double.MaxValue;
                for (int i = 0; i < ours.Count; i++)
                {
                    var dd = mid < ours[i].Start ? ours[i].Start - mid : mid > ours[i].End ? mid - ours[i].End : 0;
                    if (dd < bestD) { bestD = dd; best = i; }
                }
                if (best >= 0 && bestD <= 0.5) (beside[best][k] ??= []).Add(One(u.Text)); else alone.Add((u.Start, k, One(u.Text)));
            }
        for (int i = 0; i < ours.Count; i++)
        {
            var cols = new string[n]; cols[0] = (heard != null && heard[i] ? "~" : "") + One(ours[i].Text);
            for (int k = 0; k < tracks.Count; k++) cols[k + 1] = beside[i][k] is { } b ? string.Join(" ", b) : "";
            rows.Add((ours[i].Start, order++, cols));
        }
        foreach (var (t, k, text) in alone) { var cols = new string[n]; cols[k + 1] = text; rows.Add((t, order++, cols)); }
        var lines = rows.Select(r => (r.T, r.Order, Line: $"[{Clock(r.T)}] " + string.Join(" | ", r.Cols.Select(x => string.IsNullOrEmpty(x) ? "-" : x)))).ToList();
        foreach (var f in faces ?? []) lines.Add((f.T, -1, $"[{Clock(f.T)}] (faces {string.Join(", ", f.Clusters)})"));
        return lines.OrderBy(r => r.T).ThenBy(r => r.Item2).Select(r => r.Line).ToList();
    }

    const string Surnames = "王李张刘陈杨黄赵吴周徐孙马朱胡郭何高林罗郑梁谢宋唐许韩冯邓曹彭曾肖田董袁潘于蒋蔡余杜叶程苏魏吕丁任沈姚卢姜崔钟谭陆汪范金石廖贾夏韦付方白邹孟熊秦邱江尹薛闫段雷侯龙史陶黎贺顾毛郝龚邵万钱严覃武戴莫孔向汤楚傅温萧柳慕沐容霍薄厉宫纪乔司顾";
    const string Titles = "总|少|小姐|先生|太太|夫人|秘书|经理|助理|医生|老师|律师|警官|叔|姨|伯|爷|董";
    const string Particles = "的了吗呢吧啊不这是有在就也都和与说";
    static readonly HashSet<string> EnglishStop = [.. "I I'm I'll I've I'd OK Okay Mr Mrs Miss Ms Dr God Oh Yes No Hey Boss Mom Dad What Why How Who Where When You We He She It They This That Don't Let's Is Are Do Did Can Will Just So And But If Well Please Sorry Thank Thanks Come Go Look Wait Stop Good Hello Hi Grandpa Grandma Uncle Aunt Auntie Brother Sister Sir Madam Master Young Old Your My His Her Our Their Don Ah Wow Huh Alright Right Really Then Now Here There Not All Never".Split(' ')];

    /// <summary>Words that look like names, with how many lines have them (the model checks them; many are ordinary words): surname-led, name-and-title, short lines that may be a call, capitalised English words.</summary>
    public static (List<(string W, int N)> Names, List<(string W, int N)> Titles, List<(string W, int N)> Short, List<(string W, int N)> English) Candidates(IEnumerable<string> zhLines, IEnumerable<string> enLines)
    {
        var zh = zhLines.Select(One).ToList(); var en = enLines.Select(One).ToList();
        static Dictionary<string, int> Count(IEnumerable<IEnumerable<string>> perLine)
        {
            var c = new Dictionary<string, int>();
            foreach (var l in perLine) foreach (var w in l.Distinct()) c[w] = c.GetValueOrDefault(w) + 1;
            return c;
        }
        var names = Count(zh.Select(l => Enumerable.Range(0, l.Length).Where(i => Surnames.Contains(l[i])).SelectMany(i => new[] { 2, 3 }.Where(n => i + n <= l.Length).Select(n => l.Substring(i, n)))
            .Where(w => w.All(ch => ch >= '㐀' && ch <= '鿿') && !Particles.Contains(w[^1]))));
        foreach (var w in names.Keys.Where(w => w.Length == 2).ToList())   // 楚若 is part of 楚若雪: keep the longer one
            if (names.Where(x => x.Key.Length == 3 && x.Key.StartsWith(w)).Any(x => x.Value * 5 >= names[w] * 4)) names.Remove(w);
        var titled = Count(zh.Select(l => Regex.Matches(l, $@"(?<![的多不没是事家她他我你])[\p{{IsCJKUnifiedIdeographs}}](?:{Titles})").Select(m => m.Value)));
        var shortLines = Count(zh.Select(l => Regex.IsMatch(l, @"^[\p{IsCJKUnifiedIdeographs}]{2,3}$") ? new[] { l } : []));
        var caps = Count(en.Select(l => Regex.Matches(l, @"\b[A-Z][a-z]+\b").Where(m => m.Index > 0 && !EnglishStop.Contains(m.Value)).Select(m => m.Value)));
        static List<(string, int)> Top(Dictionary<string, int> c, int min, int max) => c.Where(x => x.Value >= min).OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Take(max).Select(x => (x.Key, x.Value)).ToList();
        return (Top(names, 3, 40), Top(titled, 2, 30), Top(shortLines.Where(x => !AddressWords.Contains(x.Key)).ToDictionary(), 2, 30), Top(caps, 2, 40));
    }

    /// <summary>The whole prompt: intro, the evidence, the lines, the name candidates, the rules, the answer's shape. One message; the model replies with the JSON only.</summary>
    public static string FullPrompt(PromptFile pf, Dictionary<string, string> inputs, IReadOnlyList<ShapeCue> ours, IReadOnlyList<(string Lang, IReadOnlyList<ShapeCue> Cues)> tracks, string upload, bool[]? heard = null, IReadOnlyList<(double T, List<int> Clusters)>? faces = null)
    {
        var rows = Rows(ours, tracks, heard, faces);
        var cols = new List<string> { "our Chinese" }; cols.AddRange(tracks.Select(t => $"the uploader's {(t.Lang.StartsWith("en") ? "English" : t.Lang.StartsWith("zh") ? "Chinese" : t.Lang)} subtitles"));
        var v = new Dictionary<string, string>(inputs) { ["cueCount"] = rows.Count.ToString(), ["columns"] = string.Join(", ", cols),
            ["faces"] = faces is { Count: > 0 } ? $"Rows like `[0:09:30] (faces 3, 2)` say which faces were on screen at that moment: face recognition on frames sampled about every 4 s ({faces.Count} moments); a number is one person all through the drama, not yet tied to a name." : "" };
        var c = Candidates(ours.Select(x => x.Text).Concat(tracks.Where(t => t.Lang.StartsWith("zh")).SelectMany(t => t.Cues.Select(x => x.Text))), tracks.Where(t => t.Lang.StartsWith("en")).SelectMany(t => t.Cues.Select(x => x.Text)));
        static string L(List<(string W, int N)> xs) => xs.Count == 0 ? "none" : string.Join(", ", xs.Select(x => $"{x.W} {x.N}"));
        var sb = new StringBuilder();
        sb.AppendLine(pf.Text("intro").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("inputs", v).TrimEnd()).AppendLine();
        foreach (var r in rows) sb.AppendLine(r);
        sb.AppendLine();
        sb.AppendLine(pf.Fill("candidates", ("zhNames", L(c.Names)), ("titles", L(c.Titles)), ("shortLines", L(c.Short)), ("enNames", L(c.English))).TrimEnd()).AppendLine();
        sb.AppendLine(pf.Text("rules").TrimEnd()).AppendLine();
        if (faces is { Count: > 0 }) sb.AppendLine(pf.Text("faceRules").TrimEnd()).AppendLine();
        sb.AppendLine(pf.Fill("answer", ("upload", upload), ("example", Example(upload).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))).TrimEnd());
        return sb.ToString();
    }

    /// <summary>The JSON object in a model's reply (a code fence or words around it are tolerated).</summary>
    public static JsonObject? ParseReply(string reply)
    {
        int a = reply.IndexOf('{'), b = reply.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try { return JsonNode.Parse(reply[a..(b + 1)]) as JsonObject; } catch (JsonException) { return null; }
    }

    /// <summary>The result of a check: the roster as it will be used (with counts), what makes it unusable, and what a reviewer should look at.</summary>
    public sealed record Result(JsonObject Roster, List<string> Errors, List<string> Notes);

    static bool HasHan(string? s) => s != null && s.Any(c => c >= '㐀' && c <= '鿿');
    static string S(JsonNode? n) => (n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
    static List<string> Strings(JsonNode? n) => ((n as JsonArray) ?? []).Select(S).Where(x => x.Length > 0).Distinct().ToList();
    static readonly Regex Line = new(@"^\[(\d+:\d\d:\d\d)\] (.*)$", RegexOptions.Compiled);

    /// <summary>Lines of an export text file: (clock, text).</summary>
    public static List<(string Clock, string Text)> ReadLines(string file) =>
        File.Exists(file) ? File.ReadLines(file).Select(l => Line.Match(l)).Where(m => m.Success).Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList() : [];

    /// <summary>Checks <paramref name="a"/> against the export folder <paramref name="dir"/> (manifest.json, text.zh.txt, subs.*.txt).</summary>
    public static Result Check(JsonObject a, string dir)
    {
        var errors = new List<string>(); var notes = new List<string>();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json"))) as JsonObject ?? throw new ArgumentException(dir + ": no manifest.json");
        var upload = (string)manifest["upload"]!; var description = (string?)manifest["youtube"]?["description"] ?? "";
        var text = ReadLines(Path.Combine(dir, "text.zh.txt"));
        var subsZh = Directory.GetFiles(dir, "subs.zh*.txt").SelectMany(ReadLines).ToList();
        var subsEn = Directory.GetFiles(dir, "subs.en*.txt").SelectMany(ReadLines).ToList();
        var clocks = text.Concat(subsZh).Concat(subsEn).Select(l => l.Clock).ToHashSet();   // the prompt shows the uploader's lines' times too
        if ((int?)a["v"] != Entry.V) errors.Add($"v must be {Entry.V}");
        if (S(a["upload"]) != upload) errors.Add($"upload is \"{S(a["upload"])}\", the folder is {upload}");
        List<string> Times(JsonNode? n, string what)
        {
            var ts = Strings(n); var bad = ts.Where(t => !clocks.Contains(t)).ToList();
            if (ts.Count == 0) notes.Add($"{what}: no times");
            if (bad.Count > 0) notes.Add($"{what}: time(s) not at a line: {string.Join(", ", bad)}");
            return ts;
        }
        var actors = Entry.ActorCredits(description);   // "FL：Lin Junyi/林君怡": the actors, never a character's name
        bool IsActor(string n) => actors.Any(x => x.Equals(n, StringComparison.OrdinalIgnoreCase));
        bool InEnglish(string n) => subsEn.Any(l => Regex.IsMatch(l.Text, @"\b" + Regex.Escape(n) + @"\b", RegexOptions.IgnoreCase)) || Regex.IsMatch(description, @"\b" + Regex.Escape(n) + @"\b", RegexOptions.IgnoreCase);
        var premise = S(a["premise"]?["en"]);
        if (premise.Length == 0) errors.Add("premise.en is empty"); else if (HasHan(premise)) errors.Add("premise.en has Chinese");
        var pTimes = Times(a["premise"]?["times"], "premise");
        var chars = (a["characters"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (chars.Count == 0) errors.Add("no characters");
        if (chars.Count > 60) errors.Add($"{chars.Count} characters (at most 60)");
        // REPORT-1 stopped dramas: the same person twice (ZSbHZQ_6Lrw 君莫安 at c3 and c7) is merged into the first: same zh and en, the later one's aliases, alt and times joined in
        var merged = new List<JsonObject>();
        foreach (var c in chars)
        {
            var first = merged.FirstOrDefault(m => S(m["zh"]).Length > 0 && S(m["zh"]) == S(c["zh"]) && S(m["en"]).Equals(S(c["en"]), StringComparison.OrdinalIgnoreCase));
            if (first == null) { merged.Add(c); continue; }
            notes.Add($"WARNING: {S(c["id"])} {S(c["en"])} is the same as {S(first["id"])}: merged");
            foreach (var key in new[] { "aliases", "alt", "times" })
            {
                var into = first[key] as JsonArray ?? new JsonArray(); first[key] = into;
                foreach (var x in (c[key] as JsonArray) ?? []) if (!into.Any(y => JsonNode.DeepEquals(y, x))) into.Add(x?.DeepClone());
            }
            if (S(first["who"]).Length == 0) first["who"] = S(c["who"]);
        }
        if (merged.Count < chars.Count)   // renumber c1..; face pairings follow
        {
            var renum = new Dictionary<string, string>();
            for (int i = 0; i < chars.Count; i++) { var c = chars[i]; var m = merged.IndexOf(c); if (m < 0) m = merged.FindIndex(x => S(x["zh"]) == S(c["zh"]) && S(x["en"]).Equals(S(c["en"]), StringComparison.OrdinalIgnoreCase)); renum[S(c["id"]).Length > 0 ? S(c["id"]) : "c" + (i + 1)] = "c" + (m + 1); }
            foreach (var f in (a["faces"] as JsonArray)?.OfType<JsonObject>() ?? []) if (renum.TryGetValue(S(f["c"]), out var nid)) f["c"] = nid;
            for (int i = 0; i < merged.Count; i++) merged[i]["id"] = "c" + (i + 1);
            chars = merged;
        }
        var outChars = new JsonArray(); var owner = new Dictionary<string, string>();   // a name (zh, or an alias of kind name) -> the id it belongs to; titles may be shared
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i]; var id = S(c["id"]); var want = "c" + (i + 1); var label = $"{want} {S(c["en"])}";
            if (id != want) errors.Add($"character {i + 1}: id \"{id}\", expected \"{want}\"");
            string zh = S(c["zh"]), en = S(c["en"]);
            // a Latin or empty zh is allowed (Lisa, David, Oreo the dog: the text never gives them a Chinese name)
            if (zh.Length > 0 && !HasHan(zh)) notes.Add($"{label}: zh \"{zh}\" has no Chinese: kept as given");
            if (en.Length == 0) errors.Add($"{label}: en is empty"); else if (HasHan(en)) errors.Add($"{label}: en \"{en}\" has Chinese");
            List<string> alt = Strings(c["alt"]);
            // roster-6: each alias is {zh, kind}: "name" (this person only) or "title" (may fit several people); a plain string counts as a name. Misspellings are not listed (owner).
            var aliasKind = new Dictionary<string, string>();
            foreach (var x in (c["aliases"] as JsonArray) ?? [])
            {
                var z = x is JsonObject o ? S(o["zh"]) : S(x); var k = x is JsonObject o2 ? S(o2["kind"]) : "name";
                if (z.Length == 0 || z == zh || aliasKind.ContainsKey(z)) continue;
                if (k is not ("name" or "title")) { notes.Add($"{label}: alias \"{z}\" has kind \"{k}\" (name or title): taken as a title"); k = "title"; }
                aliasKind[z] = k;
            }
            var aliases = aliasKind.Keys.ToList();
            foreach (var x in alt.Where(HasHan)) errors.Add($"{label}: alt \"{x}\" has Chinese (alt is the uploader's other names, e.g. English)");
            // an other name the uploader's English and the description never use is not one (the first answer gave the ACTORS' names from the YouTube title); the same as the pinyin adds nothing
            foreach (var x in alt.Where(x => TitleWord.IsMatch(x)).ToList()) { alt.Remove(x); notes.Add($"{label}: alt \"{x}\" removed (a title, not another name)"); }
            foreach (var x in alt.Where(x => !HasHan(x) && (IsActor(x) || !InEnglish(x) || x.Equals(en, StringComparison.OrdinalIgnoreCase))).ToList()) { alt.Remove(x); notes.Add($"{label}: alt \"{x}\" removed ({(IsActor(x) ? "an actor's name in the description's credits" : x.Equals(en, StringComparison.OrdinalIgnoreCase) ? "the same as en" : "not in the uploader's English or the description")})"); }
            foreach (var x in aliases.Where(IsActor).ToList()) { aliases.Remove(x); notes.Add($"{label}: alias \"{x}\" removed (an actor's name in the description's credits)"); }
            if (AddressWords.Contains(zh)) { notes.Add($"{label}: zh \"{zh}\" is a form of address, not a name: cleared"); zh = ""; }
            foreach (var x in aliases.Where(AddressWords.Contains).ToList()) { aliases.Remove(x); notes.Add($"{label}: alias \"{x}\" removed (said to many people)"); }
            foreach (var x in aliases.Where(x => !HasHan(x))) notes.Add($"{label}: alias \"{x}\" has no Chinese");
            if (zh.Length == 0 && aliases.Count > 0) notes.Add($"{label}: no zh, but called {string.Join("/", aliases)}");
            var nameKind = aliases.Where(x => aliasKind[x] == "name").ToList(); var titles = aliases.Where(x => aliasKind[x] == "title").ToList();
            foreach (var n in new[] { zh }.Where(x => x.Length > 0).Concat(nameKind))
                if (owner.TryGetValue(n, out var other) && other != want)
                    // shared title -> a warning; a shared name is kept and flagged (twins, impersonation, an assumed identity: N-K_pnqXgwY, AURxrNNArOI)
                    notes.Add(ZhTitle.IsMatch(n) || TitleWord.IsMatch(n) || AddressWords.Contains(n) ? $"WARNING: {label}: title \"{n}\" is shared with {other}" : $"FLAG: {label}: name \"{n}\" is shared with {other} (kept: twins, impersonation or an assumed identity?)");
                else owner[n] = want;
            var who = S(c["who"]); if (who.Length == 0) notes.Add($"{label}: who is empty"); else if (HasHan(who)) errors.Add($"{label}: who has Chinese");
            var times = Times(c["times"], label);
            // how often the text names this character (its name or a name alias; its titles apart, as they may mean others) and how often the uploader's English uses an alt name: the reviewer's check
            var names = new[] { zh }.Concat(nameKind).Where(x => x.Length > 0).ToList();
            int titleLines = titles.Count == 0 ? 0 : text.Count(l => titles.Any(n => l.Text.Contains(n, StringComparison.Ordinal)));
            int lines = names.Count == 0 ? 0 : text.Count(l => names.Any(n => l.Text.Contains(n, StringComparison.Ordinal)));
            int zhSubs = names.Count == 0 ? 0 : subsZh.Count(l => names.Any(n => l.Text.Contains(n, StringComparison.Ordinal)));
            int altLines = alt.Count == 0 ? 0 : subsEn.Count(l => alt.Any(n => Regex.IsMatch(l.Text, @"\b" + Regex.Escape(n) + @"\b", RegexOptions.IgnoreCase)));
            if (zh.Length > 0 && lines == 0 && zhSubs == 0 && titleLines == 0) notes.Add($"{label}: \"{zh}\" and its aliases are in no line of the text");
            outChars.Add(new JsonObject
            {
                ["id"] = want, ["zh"] = zh, ["en"] = en, ["alt"] = Arr(alt), ["aliases"] = new JsonArray(aliases.Select(x => (JsonNode?)new JsonObject { ["zh"] = x, ["kind"] = aliasKind[x] }).ToArray()), ["who"] = who, ["times"] = Arr(times),
                ["named"] = new JsonObject { ["textLines"] = lines, ["titleLines"] = titleLines, ["uploaderZhLines"] = zhSubs, ["uploaderEnLines"] = altLines },
            });
        }
        // roster-7: the face pairings: a face seen in the drama, a roster id or "?", times at lines
        var seenFaces = Chunks.FacesAt(dir).SelectMany(f => f.Clusters).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        var facePairs = new JsonArray(); var pairedFaces = new HashSet<int>();
        foreach (var f in (a["faces"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (f["face"] is not JsonValue fv || !fv.TryGetValue<int>(out var face)) { notes.Add("a face pairing without a face number: dropped"); continue; }
            var fc = S(f["c"]); if (fc.Length == 0) fc = "?";
            if (!seenFaces.ContainsKey(face)) { notes.Add($"face {face}: never seen: dropped"); continue; }
            if (fc != "?" && !outChars.Any(c => (string?)c!["id"] == fc)) { notes.Add($"face {face}: \"{fc}\" is not a character of this roster: \"?\""); fc = "?"; }
            if (!pairedFaces.Add(face)) { notes.Add($"face {face}: paired twice: the first kept"); continue; }
            var fs = S(f["sure"]) is "high" ? "high" : "low";
            facePairs.Add(new JsonObject { ["face"] = face, ["c"] = fc, ["sure"] = fs, ["seen"] = seenFaces[face], ["times"] = Arr(Times(f["times"], $"face {face}")) });
        }
        var roster = new JsonObject
        {
            ["v"] = Entry.V, ["kind"] = "roster", ["upload"] = upload, ["source"] = S(a["source"]), ["promptVersion"] = (string?)manifest["promptVersion"],
            ["premise"] = new JsonObject { ["en"] = premise, ["times"] = Arr(pTimes) }, ["characters"] = outChars,
        };
        if (seenFaces.Count > 0) roster["faces"] = facePairs;
        return new Result(roster, errors, notes);
    }

    static JsonArray Arr(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    /// <summary>A reviewer's view: one line per character.</summary>
    public static string Table(JsonObject roster)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"premise: {roster["premise"]?["en"]}");
        foreach (var c in ((JsonArray)roster["characters"]!).OfType<JsonObject>())
        {
            string L(string k) => string.Join("/", ((JsonArray)c[k]!).Select(x => (string)x!));
            string A(string kind) => string.Join("/", ((JsonArray)c["aliases"]!).Where(x => (string?)x!["kind"] == kind).Select(x => (string)x!["zh"]!));
            var n = c["named"]!;
            sb.AppendLine($"{c["id"],-4} {c["zh"]} {c["en"]}" + (L("alt") is { Length: > 0 } al ? $" (alt {al})" : "") + (A("name") is { Length: > 0 } ak ? $" aka {ak}" : "") + (A("title") is { Length: > 0 } tt ? $" titles {tt}" : "")
                + $" | named in {n["textLines"]} lines" + ((int)n["titleLines"]! > 0 ? $", titles in {n["titleLines"]}" : "") + ((int)n["uploaderEnLines"]! > 0 ? $", alt in {n["uploaderEnLines"]} English lines" : "") + $" | {c["who"]}");
        }
        var names = ((JsonArray)roster["characters"]!).OfType<JsonObject>().ToDictionary(c => (string)c["id"]!, c => (string)c["en"]!);
        foreach (var f in ((JsonArray?)roster["faces"] ?? []).OfType<JsonObject>())
            sb.AppendLine($"face {f["face"],-3} -> {f["c"],-3} {(names.TryGetValue((string)f["c"]!, out var nm) ? nm : "not in the roster"),-28} ({f["sure"]}, seen {f["seen"]}x) {string.Join(", ", ((JsonArray)f["times"]!).Select(x => (string)x!))}");
        return sb.ToString();
    }

    public static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
