using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.166 the adopted describe flow (briefs/describe-windowed-csharp.md): the blocks, window cuts, prompts and folds of drama-index scripts/describe_windowed.py
/// (describe-v4-flow 17be91d, the faces-b trial: face rows on, time markers), ported as they are: every text here is byte-identical to the script's. The fix-up
/// prompt is the trial's arm F (scripts/describe_v4/opus_cli_trial.py). Pure functions over local files; the calls are in <see cref="WindowedRun"/>.
/// </summary>
public static class Windowed
{
    static readonly Regex TL = new(@"^\[(\d+):(\d\d):(\d\d)\]\s?(.*)$", RegexOptions.Compiled);
    static readonly Regex Clock = new(@"^\d+:\d\d:\d\d$", RegexOptions.Compiled);

    public static string Hms(long t) => $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}";
    public static int Secs(string s) { var p = s.Split(':'); return int.Parse(p[0]) * 3600 + int.Parse(p[1]) * 60 + int.Parse(p[2]); }
    public static bool IsClock(string? s) => s != null && Clock.IsMatch(s);

    /// <summary>One transcript row: its second and its text ("[h:mm:ss] zh | en" or "[h:mm:ss] (on screen: f3, f7)").</summary>
    public sealed record Row(int T, string Text);

    static double Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue s && s.TryGetValue<string>(out var t) ? double.Parse(t, System.Globalization.CultureInfo.InvariantCulture) : 0;
    static JsonObject Obj(string file) => JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new FormatException(file + " is not a JSON object");

    /// <summary>face_rows: '(on screen: f3, f7)' rows from the export's faces.json ({t, cluster} samples), a row whenever the visible set changes.</summary>
    public static List<Row> FaceRows(string facesJson)
    {
        if (!File.Exists(facesJson)) return [];
        var by = new SortedDictionary<int, SortedSet<int>>();
        foreach (var x in (JsonNode.Parse(File.ReadAllText(facesJson)) as JsonArray) ?? [])
        {
            int t = (int)Num(x?["t"]), c = (int)Num(x?["cluster"]);
            if (!by.TryGetValue(t, out var s)) by[t] = s = [];
            s.Add(c);
        }
        var outRows = new List<Row>(); string? last = null;
        foreach (var (t, set) in by)
        {
            var s = string.Join(", ", set.Select(c => "f" + c));
            if (s != last) { outRows.Add(new Row(t, $"[{Hms(t)}] (on screen: {s})")); last = s; }
        }
        return outRows;
    }

    /// <summary>The English track: the first readable subs.en*.txt in gate.json (subs.en.txt first, OCR tracks last), else null.</summary>
    public static string? EnglishTrack(JsonObject gate) =>
        ((gate["tracks"] as JsonObject) ?? [])
            .Where(kv => kv.Key.StartsWith("subs.en", StringComparison.Ordinal) && (kv.Value?["junk"] is { } j ? Num(j) : 1) < 0.5 && (kv.Value?["lines"] is { } l ? Num(l) : 0) > 0)
            .Select(kv => kv.Key)
            .OrderBy(f => f != "subs.en.txt").ThenBy(f => f.Contains("ocr")).ThenBy(f => f, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>load_lines: our Chinese plus ONE English track merged by second ("[h:mm:ss] zh | en"); a face row goes before a line of the same second.</summary>
    public static (List<Row> Rows, string? En) LoadLines(string dir, string facesJson, bool faces = true)
    {
        var gate = Obj(Path.Combine(dir, Gate.File));
        var rows = new SortedDictionary<int, string[]>();
        void Add(string f, int col)
        {
            var p = Path.Combine(dir, f);
            if (!File.Exists(p)) return;
            foreach (var l in File.ReadLines(p, Encoding.UTF8))
            {
                var m = TL.Match(l);
                if (!m.Success) continue;
                int t = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value);
                if (!rows.TryGetValue(t, out var v)) rows[t] = v = ["-", "-"];
                var s = m.Groups[4].Value.Trim(); v[col] = s.Length == 0 ? "-" : s;
            }
        }
        Add("text.zh.txt", 0);
        var en = EnglishTrack(gate);
        if (en != null) Add(en, 1);
        var lines = rows.Select(kv => (kv.Key, K: 1, Text: $"[{Hms(kv.Key)}] {kv.Value[0]}" + (en != null ? $" | {kv.Value[1]}" : ""))).ToList();
        var fr = faces ? FaceRows(facesJson).Select(r => (Key: r.T, K: 0, r.Text)) : [];
        var all = fr.Concat(lines).OrderBy(x => x.Key).ThenBy(x => x.K).ThenBy(x => x.Text, StringComparer.Ordinal).Select(x => new Row(x.Key, x.Text)).ToList();
        return (all, en);
    }

    static string Prompt(string dir) => File.ReadAllText(Path.Combine(dir, Roster.PromptFileName)).Replace("\r", "");

    /// <summary>H: the video (from roster.prompt.md's "About the video") and what the transcript columns are.</summary>
    public static string H(string dir, string? en)
    {
        var p = Prompt(dir);
        int a = p.IndexOf("## About the video", StringComparison.Ordinal), b = p.IndexOf("## The lines", StringComparison.Ordinal);
        var lang = "our Chinese (burned-in subtitles read by OCR; a line starting with ~ is from speech recognition)" + (en != null ? ", then the uploader's English subtitles (" + en + "), separated by \" | \"; \"-\" where a column has nothing" : "");
        return "# H: the video\n" + p[a..b].Trim() + $"\n- Text in the transcript sections: {lang}.\n";
    }

    public static string T(int n, int nw, IReadOnlyList<Row> rows) =>
        $"\n# T[{n}]: transcript section {n} of {nw}, {Hms(rows[0].T)} to {Hms(rows[^1].T)}\n" + string.Join("\n", rows.Select(r => r.Text)) + "\n";

    /// <summary>W: window n's results, R[n] then C[n] (Python json.dumps, sort_keys, ensure_ascii off).</summary>
    public static string W(int n, JsonObject r)
    {
        var s = new StringBuilder($"\n# R[{n}]: roster entries added or changed in section {n}\n");
        if (n == 1 && Truthy(r["premise"])) s.Append("premise: ").Append(Py(r["premise"], true)).Append('\n');
        foreach (var c in (r["characters"] as JsonArray) ?? []) s.Append(Py(c, true)).Append('\n');
        s.Append($"# C[{n}]: claims for section {n}\n");
        foreach (var c in (r["claims"] as JsonArray) ?? []) s.Append('[').Append(string.Join(", ", Strs(c?["times"]))).Append("] ").Append(PyStr(c?["claim"])).Append('\n');
        return s.ToString();
    }

    /// <summary>windows: about 30-minute sections cut at the longest gap between 0.8 and 1.1 of the length, with a 60 s overlap; the last may run to 1.3.</summary>
    public static List<(int Start, int End)> Windows(IReadOnlyList<int> secs, int wmin = 30)
    {
        int wd = wmin * 60, start = 0, len = secs.Count; var res = new List<(int, int)>();
        while (start < len)
        {
            int t0 = secs[start];
            if (secs[^1] - t0 <= wd * 1.3) { res.Add((start, len)); break; }
            int end = -1, best = int.MinValue;
            for (int k = start + 1; k < len; k++)
                if (t0 + 0.8 * wd <= secs[k] && secs[k] <= t0 + 1.1 * wd && secs[k] - secs[k - 1] > best) { best = secs[k] - secs[k - 1]; end = k; }
            if (end < 0) { end = len; for (int k = start + 1; k < len; k++) if (secs[k] > t0 + wd) { end = k; break; } }
            res.Add((start, end)); int nxt = end;
            while (nxt > start + 1 && secs[end - 1] - secs[nxt - 1] < 60) nxt--;
            start = Math.Max(nxt, start + 1);
        }
        return res;
    }

    public static string RosterRules(string dir)
    {
        var p = Prompt(dir);
        int a = p.IndexOf("## What to write", StringComparison.Ordinal), b = p.IndexOf("## Your reply", StringComparison.Ordinal);
        return p[a..b].Trim();
    }

    /// <summary>I.window: the window step's instructions (faces on: record_window_faces).</summary>
    public static string IWindow(string dir, int n, int nw, string newFrom, string ids, bool faces = true, bool whole = false)
    {
        var s = $"\n# I.window\nThe data above: H the video; R[k] and C[k] the roster entries and claims from the earlier sections; ROSTER the roster as it stands now (merged; read it first); T[{n}] the lines of section {n} of {nw}. "
            + "The lines do not say who speaks: work it out from the exchange (a name in a line is usually the person spoken TO). Before you write a claim, make sure who says and does what in the lines it rests on.\n\n"
            + RosterRules(dir).Replace("in this order", "continuing after the ids already used") + "\n\n"
            + "**claims**: short statements in story order for THIS section only, new events from " + newFrom + " on (about 12 to 20 per 30 minutes): who does what to whom, what someone learns, decides, hides or reveals, and why "
            + "when the drama says why. FULL names as the roster writes them, never a surname alone. Each with `times`: 1 to 3 times copied exactly from T. Spoilers are wanted"
            + (n == nw ? " (this is the last section: carry the story to its ending)." : ".") + "\n";
        if (n == 1)
            s += "**premise** and the FIRST claims: state the premise as the drama sets it up, plainly, even when the lines only hint at it: whether someone is reborn into an earlier time of their own life, "
                + "transmigrates into another body or a book, travels in time, has a system, a countdown or a deadline, swaps identities, or makes a contract marriage, and who.\n";
        else
            s += $"**premise**: null (it was given in section 1). **characters**: ONLY characters new in this section (ids continue after {ids}) and roster characters this section adds something to (same id, the full entry with the addition). Do not repeat the others.\n";
        s += CheckBeforeAdding;
        if (whole) s += "The roster was written from the whole transcript: add a character only when a claim of this section needs someone it does not have.\n";
        if (faces)
        {
            s += "**faces**: rows like `(on screen: f3, f7)` say which faces are seen from then on (face recognition on frames about every 4 s); a face id is the same person through the whole drama"
                + ". A row names who is VISIBLE, not who speaks: the speaker is often, not always, on screen, and the camera may show the listener. "
                + "Use the rows to check who says and does what. In each character entry you write, `faces` lists the face ids that are this character (for example [\"f3\"]) when the lines make it clear "
                + "(named or addressed while that face is on screen, and it holds across scenes); else []. `faces` is advisory: code makes the final pick from the evidence. "
                  + "Also give `candidates`: up to 3 faces that may be this character, best first, each {face, why} (why: who is addressed or speaking at which times while that face is on screen). A face tied in R[k] above is a candidate for that character.\n";
            return s + "Call record_window_faces.\n";
        }
        return s + "Do not list faces. Call record_window.\n";
    }

    public static string IData(string tool) => tool == "record_plot" ? "\n# I.data\nCall record_plot with an empty outline.\n" : $"\n# I.data\nCall {tool} with empty lists and premise null.\n";

    /// <summary>The 'new events from' time of window n.</summary>
    public static string NewFrom(IReadOnlyList<Row> rows, List<(int Start, int End)> ws, int n) => n == 1 ? Hms(rows[ws[0].Start].T) : Hms(rows[ws[n - 2].End - 1].T + 1);

    static IEnumerable<string> Strs(JsonNode? a) => (a as JsonArray ?? []).Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : x?.ToJsonString() ?? "None");

    static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonArray a => a.Count > 0,
        JsonObject o => o.Count > 0,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        _ => true,
    };

    /// <summary>merge: a window's characters into the roster (same id: zh, en, who replaced when given; alt, aliases, times added; faces replaced when given).</summary>
    public static JsonArray Merge(JsonArray roster, JsonArray? add, IReadOnlyDictionary<string, string>? gone = null)
    {
        foreach (var cn in add ?? [])
        {
            if (cn is not JsonObject c0) continue;
            var c = c0; var id = PyStr(c["id"]);
            if (gone != null && Redirect(gone, id) is { } kept && kept != id) { c = (JsonObject)c0.DeepClone(); c["id"] = kept; id = kept; }   // D3: a dropped id is never reused; it means its keep
            var o = roster.OfType<JsonObject>().FirstOrDefault(x => PyStr(x["id"]) == id);
            if (o == null) { roster.Add(c.DeepClone()); continue; }
            foreach (var k in new[] { "zh", "en", "who" }) if (Truthy(c[k])) o[k] = c[k]!.DeepClone();
            o["alt"] = Arr(Strs(o["alt"]).Concat(Strs(c["alt"])).Distinct());
            var have = (o["aliases"] as JsonArray ?? []).Select(x => PyStr(x?["zh"])).ToHashSet();
            var aliases = new JsonArray((o["aliases"] as JsonArray ?? []).Select(x => x?.DeepClone()).ToArray());
            foreach (var x in c["aliases"] as JsonArray ?? []) if (!have.Contains(PyStr(x?["zh"]))) aliases.Add(x?.DeepClone());
            o["aliases"] = aliases;
            o["times"] = Arr(Strs(o["times"]).Concat(Strs(c["times"])).Distinct().Take(4));
            if (c["candidates"] is JsonArray cds && cds.Count > 0)
            {   // face pairing v1: the model's candidates (kept: first 3 distinct faces, the latest window's first)
                var all = cds.OfType<JsonObject>().Concat((o["candidates"] as JsonArray ?? []).OfType<JsonObject>()).GroupBy(x => PyStr(x["face"]).TrimStart('f')).Select(g => g.First()).Take(3);
                o["candidates"] = new JsonArray(all.Select(x => (JsonNode?)x.DeepClone()).ToArray());
            }
            if (c.ContainsKey("faces"))
            {
                var f = Strs(c["faces"]).Distinct().ToList();
                o["faces"] = f.Count > 0 ? Arr(f) : Truthy(o["faces"]) ? o["faces"]!.DeepClone() : new JsonArray();
            }
        }
        return roster;
    }

    static JsonArray Arr(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode?)x).ToArray());

    /// <summary>The id a dropped id now means (follows chains of merges); the id itself when it was not dropped.</summary>
    public static string? Redirect(IReadOnlyDictionary<string, string> gone, string id) { var seen = new HashSet<string>(); while (gone.TryGetValue(id, out var k) && seen.Add(id)) id = k; return id; }

    /// <summary>D1: the roster so far as one block, one line per character: id, name (Chinese), aliases, who, faces, first and last time.</summary>
    public static string RosterBlock(JsonArray roster, string heading)
    {
        var sb = new StringBuilder($"\n# {heading}\n");
        if (roster.Count == 0) return sb.Append("(empty: no character yet)\n").ToString();
        foreach (var c in roster.OfType<JsonObject>())
        {
            var times = Strs(c["times"]).Where(IsClock).OrderBy(Secs).ToList();
            var alt = Strs(c["alt"]).Concat((c["aliases"] as JsonArray ?? []).Select(x => PyStr(x?["zh"]))).Where(x => x.Length > 0 && x != "None").Distinct().ToList();
            var faces = Strs(c["faces"]).ToList();
            sb.Append($"{PyStr(c["id"])} {PyStr(c["en"])} ({PyStr(c["zh"])})")
              .Append(alt.Count > 0 ? "; also: " + string.Join(", ", alt) : "")
              .Append($"; who: {PyStr(c["who"])}")
              .Append(faces.Count > 0 ? "; faces: " + string.Join(", ", faces) : "")
              .Append(times.Count > 0 ? $"; seen {times[0]} to {times[^1]}" : "").Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>D2/D3: the window instructions on the roster so far: check before adding, and `same` rows.</summary>
    public const string CheckBeforeAdding = "**Check before adding.** Before you add a character, look for them in the roster so far above. A new name, title, nickname, married name or role for someone already there "
        + "(\"Master Ling\" for a man already listed, \"Mrs. Fu\" for a woman already listed, \"the aunt\") is that SAME id, sent again with the new name added to `alt`, never a new entry. "
        + "A person with no name (a servant, a crowd, \"the shop's craftsmen\") is added only when a claim of this section needs them, and a group is never a character.\n"
        + "**same**: when this section shows that two roster entries are ONE person (an identity is revealed, a nickname turns out to be a known character), a row {keep: the id to keep, drop: the other id, why, times: 1 to 3 times from THIS section that show it}; else [].\n";

    /// <summary>
    /// D3/D4/D5: merges a same-person row (drop into keep) for windows, the fix-up and the repair alike. Guards: both ids exist and differ, why is not empty, times are clocks and, when
    /// <paramref name="lo"/>/<paramref name="hi"/> are given, inside that section. On success the names of drop become aliases of keep, alt, aliases, times and faces are joined, drop leaves the
    /// roster, the window records' drop entries are renamed keep, and <paramref name="gone"/> records drop -> keep. Returns null, or why the row was refused (the row is not applied).
    /// </summary>
    public static string? MergeSame(JsonArray roster, Dictionary<string, string> gone, string keep, string drop, string why, IEnumerable<string> times, IReadOnlyList<JsonObject>? windows = null, int? lo = null, int? hi = null)
    {
        keep = (Redirect(gone, keep.Trim()) ?? keep).Trim(); drop = (Redirect(gone, drop.Trim()) ?? drop).Trim();
        var k = roster.OfType<JsonObject>().FirstOrDefault(x => PyStr(x["id"]) == keep); var d = roster.OfType<JsonObject>().FirstOrDefault(x => PyStr(x["id"]) == drop);
        var ts = times.ToList();
        if (k == null) return $"no character {keep}";
        if (d == null) return $"no character {drop}";
        if (keep == drop) return "keep and drop are the same id";
        if (string.IsNullOrWhiteSpace(why)) return "no why";
        if (ts.Any(t => !IsClock(t))) return "a time that is not a clock";
        if (lo != null && hi != null && ts.Any(t => Secs(t) < lo - 1 || Secs(t) > hi + 1)) return $"a time outside this section ({Hms(lo.Value)} to {Hms(hi.Value)})";
        var names = new[] { PyStr(d["en"]), PyStr(d["zh"]) }.Concat(Strs(d["alt"])).Where(x => x.Length > 0 && x != "None" && x != PyStr(k["en"]) && x != PyStr(k["zh"]));
        k["alt"] = Arr(Strs(k["alt"]).Concat(names).Distinct());
        var have = (k["aliases"] as JsonArray ?? []).Select(x => PyStr(x?["zh"])).ToHashSet();
        var aliases = new JsonArray((k["aliases"] as JsonArray ?? []).Select(x => x?.DeepClone()).ToArray());
        foreach (var x in d["aliases"] as JsonArray ?? []) if (have.Add(PyStr(x?["zh"]))) aliases.Add(x?.DeepClone());
        k["aliases"] = aliases;
        k["times"] = Arr(Strs(k["times"]).Concat(Strs(d["times"])).Distinct().OrderBy(t => IsClock(t) ? Secs(t) : int.MaxValue).ToList() is var all && all.Count > 4 ? new[] { all[0], all[1], all[^2], all[^1] } : all);
        var fs = Strs(k["faces"]).Concat(Strs(d["faces"])).Distinct().ToList();
        if (fs.Count > 0) k["faces"] = Arr(fs);
        roster.Remove(d); gone[drop] = keep;
        foreach (var w in windows ?? []) foreach (var c in (w["characters"] as JsonArray ?? []).OfType<JsonObject>().Where(c => PyStr(c["id"]) == drop)) c["id"] = keep;
        return null;
    }

    /// <summary>A window answer's `same` rows merged with <see cref="MergeSame"/> (times inside the section). Each row listed with applied or dropped and why.</summary>
    public static JsonArray ApplySame(JsonArray roster, Dictionary<string, string> gone, JsonArray? same, string source, IReadOnlyList<JsonObject>? windows = null, int? lo = null, int? hi = null)
    {
        var listed = new JsonArray();
        foreach (var s in (same ?? []).OfType<JsonObject>())
        {
            var rec = (JsonObject)s.DeepClone(); rec["source"] = source;
            var not = MergeSame(roster, gone, PyStr(s["keep"]), PyStr(s["drop"]), s["why"] is JsonValue ? PyStr(s["why"]) : "", Strs(s["times"]), windows, lo, hi);
            rec["applied"] = not == null; if (not != null) rec["dropped"] = not;
            listed.Add(rec);
        }
        return listed;
    }


    /// <summary>step_rules: the 'What to write' part (from <paramref name="cut"/> up to '## Your reply') of an existing step prompt, or null.</summary>
    public static string? StepRules(string file, string cut = "## What to write")
    {
        if (!File.Exists(file)) return null;
        var t = File.ReadAllText(file).Replace("\r", "");
        int i = t.IndexOf(cut, StringComparison.Ordinal);
        if (i < 0) return null;
        t = t[i..];
        int j = t.IndexOf("## Your reply", StringComparison.Ordinal);
        return (j >= 0 ? t[..j] : t).Trim();
    }

    public const string TagsAbove = "Above is ONE Chinese short drama: its characters, the facts of its story (claims with times; the first ones state the premise) and its plot outline.";

    /// <summary>D_INSTR: step -> (the export's prompt file, the lead sentence).</summary>
    public static readonly IReadOnlyDictionary<string, (string Rel, string Lead)> DInstr = new Dictionary<string, (string, string)>
    {
        ["plot"] = ("summary/plot.prompt.md", "Write the plot outline of the whole drama from R and C above (the roster and the claims of every section)."),
        ["description"] = ("summary/description.prompt.md", "Write the title and the description from R and C above. The description and the title follow the opening (the claims of the first third) and do not spoil later turns. officialName: the drama's own name only exactly as the uploader gives it (zh as given, never filled from your own knowledge), else null."),
        ["cast"] = ("cast/prompt.md", "Write the cast from R and C above: each who-line says who the character is AS FIRST SHOWN, without later reveals."),
        ["tags"] = ("tags/prompt.md", "Tag the drama from R and C above (the claims; the first ones state the premise). In each why, name people by their FULL name as in R."),
    };

    /// <summary>K: the tags step's rules and trope list as a data block at the end of the D prefix ("" when the export has no tags prompt).</summary>
    public static string K(string src)
    {
        var kr = (StepRules(Path.Combine(src, "tags/prompt.md"), "# The task") ?? "").Replace(TagsAbove, "");
        return kr.Length > 0 ? $"\n# K. Tag rules and trope list (used by the tags step)\n{kr}\n" : "";
    }

    /// <summary>The instructions of D step k.</summary>
    public static string ID(string src, string k, string dd, string tool)
    {
        var (rel, lead) = DInstr[k];
        var rules = StepRules(Path.Combine(src, rel), k == "tags" ? "# The task" : "## What to write") ?? "";
        if (k == "tags") rules = (dd.Contains("# K. Tag rules") ? "Follow K above (the tag rules and trope list)." : rules.Replace(TagsAbove, "")) + Checklist(TagIds(dd).Count);
        return $"\n# I.{k}\n{lead}\n\n{rules}\n\nCall {tool}.\n";
    }

    /// <summary>T4: the tag ids of K in list order (the trope list, then the genre list).</summary>
    public static List<string> TagIds(string k) => Regex.Matches(k, @"(?m)^- ([a-z0-9][a-z0-9_-]*) \|").Select(m => m.Groups[1].Value).Distinct().ToList();

    /// <summary>T4: the tags instruction's answer form: a checklist over every id of K.</summary>
    public static string Checklist(int n) =>
        $"\n# Answer form: a CHECKLIST\nGo down the tag list in K in order and decide EVERY tag, all {n} of them (the trope list, then the genre list). " +
        "Each yes tag is a row in yes, in list order: id, weight (central or present), times and why (full names), as the tag rules ask. " +
        "Each no tag is only its id in no, in list order: no reason, nothing else. Every id of the list is in yes or in no. " +
        "The period, other and wakesAs are as the rules say.\n";

    /// <summary>T5: the one follow-up when the answer left ids in neither yes nor no: those ids only, same form.</summary>
    public static string Followup(IReadOnlyList<string> ids) =>
        $"\nYour previous answer left these {ids.Count} tags of K in neither yes nor no: {string.Join(", ", ids)}. Decide each of them now, in the same form: yes rows (id, weight, times, why) and no ids. Only these ids; period, other and wakesAs may be left as before.\n";

    /// <summary>T5: a first answer and its follow-up as one answer: yes rows and no ids together (the first answer's period, other and wakesAs).</summary>
    public static JsonObject MergeFollowup(JsonObject first, JsonObject? more)
    {
        var o = (JsonObject)first.DeepClone();
        if (more == null) return o;
        foreach (var k in new[] { "yes", "no" })
        {
            var a = o[k] as JsonArray ?? new JsonArray(); o[k] = a;
            foreach (var x in more[k] as JsonArray ?? []) a.Add(x?.DeepClone());
        }
        return o;
    }

    /// <summary>T4: the checklist answer as the product's tags answer: tropes = the yes rows of list ids (weight present when missing), in list order; rows of ids outside the list are dropped as before;
    /// list ids the answer skipped count as no and come back in missing (one log line names them). The checklist is kept as checklist.</summary>
    public static (JsonObject Tags, List<string> Missing, List<string> Unknown) FromChecklist(JsonObject ans, IReadOnlyList<string> ids)
    {
        var set = ids.ToHashSet(); var rows = (ans["list"] as JsonArray ?? []).OfType<JsonObject>().ToList(); var seen = new HashSet<string>(); var unknown = new List<string>();
        // T5: the slim form: yes rows and no ids, read as the checklist rows they stand for (yes rows first, so a tag in both lists is a yes)
        if (ans["yes"] is JsonArray || ans["no"] is JsonArray)
        {
            rows = (ans["yes"] as JsonArray ?? []).OfType<JsonObject>().Select(y => { var c = (JsonObject)y.DeepClone(); c["yes"] = true; return c; }).ToList();
            rows.AddRange((ans["no"] as JsonArray ?? []).Select(n => PyStr(n).Trim()).Where(n => n.Length > 0).Select(n => new JsonObject { ["id"] = n, ["yes"] = false }));
            var pos = ids.Select((x, i) => (x, i)).GroupBy(p => p.x).ToDictionary(g => g.Key, g => g.First().i);
            rows = rows.Select((r, i) => (r, i)).OrderBy(p => pos.TryGetValue(PyStr(p.r["id"]).Trim(), out var k) ? k : int.MaxValue).ThenBy(p => p.i).Select(p => p.r).ToList();   // list order, yes before no for an id in both
        }
        var tropes = new JsonArray();
        foreach (var r in rows)
        {
            var id = PyStr(r["id"]).Trim();
            if (!set.Contains(id)) { if (id.Length > 0) unknown.Add(id); continue; }
            if (!seen.Add(id) || r["yes"] is not JsonValue y || !y.TryGetValue<bool>(out var yes) || !yes) continue;
            tropes.Add(new JsonObject { ["id"] = id, ["weight"] = PyStr(r["weight"]) is "central" ? "central" : "present", ["times"] = r["times"]?.DeepClone() ?? new JsonArray(), ["why"] = PyStr(r["why"]) });
        }
        var o = new JsonObject { ["period"] = ans["period"]?.DeepClone(), ["tropes"] = tropes, ["other"] = ans["other"]?.DeepClone() ?? new JsonArray(), ["wakesAs"] = ans["wakesAs"]?.DeepClone(), ["checklist"] = new JsonArray(rows.Select(r => (JsonNode?)r.DeepClone()).ToArray()) };
        if (ans["tropes"] is JsonArray old && rows.Count == 0) o["tropes"] = old.DeepClone();   // an answer in the old form (a stored run read again) stays as it was
        return (o, ids.Where(i => !seen.Contains(i)).ToList(), unknown);
    }

    /// <summary>0.13.175 T1: true when a tags answer has at least one list tag (tropes with an id).</summary>
    public static bool HasListTags(JsonNode? tags) => (tags?["tropes"] as JsonArray ?? []).OfType<JsonObject>().Any(t => PyStr(t["id"]) is { Length: > 0 });
    public const string NoTagsRetry = "\nYour previous answer had no tag from the list (no row was yes). Go through the list again: nearly every drama has several of them. Answer again with record_tags.\n";

    public const string IFacesHead = "\n# F: the face frames are the images above; each face's stills follow a line \"Face fN: k stills\". Answer ONE row per face, face = N (the face's own number, not an image number). Each row also gives looks: gender (woman, man or unclear), age (child, teen, 20s, 30s, 40s, 50s, 60+) and one short phrase (hair, dress: period or modern); mixed: true when the stills of that face show different people. After a face's stills may come one sheet of candidate head shots of that face, numbered 0, 1, 2... in each tile's corner, in story order. Choose the best portrait of this character by these criteria: eyes open, face toward the camera, in focus; a neutral or pleasant expression, not ill, hurt, crying, asleep, drunk or in a heavy-makeup or disguise scene; the face alone and unobstructed, with no hands, objects or subtitles over it; looks like the character's usual appearance. portrait = the number of the best tile, null when none qualifies; portraitWhy = one line on why that tile (what it shows against the criteria); unfit = the numbers of tiles whose face is not usable: blurred, covered by another person's head, hair or body, or that look like a different person (may be empty).\n# I.faces\n";

    /// <summary>0.13.171 fold fix: the face number of each image block of faces/prompt.json (file name fN_k), in order.</summary>
    public static List<int> FaceOfImages(JsonArray blocks) => blocks.Where(b => PyStr(b?["type"]) == "image").Select(b => int.Parse(Regex.Match(PyStr(b?["path"]), @"f(\d+)_").Groups[1].Value)).ToList();

    /// <summary>Per image a label, set on the first still of each face ("Face f3: 4 stills"), else null.</summary>
    public static List<string?> FaceLabels(JsonArray blocks)
    {
        var img = FaceOfImages(blocks); var res = new List<string?>();
        for (int i = 0; i < img.Count; i++) res.Add(i == 0 || img[i - 1] != img[i] ? $"Face f{img[i]}: {img.Skip(i).TakeWhile(x => x == img[i]).Count()} stills" : null);
        return res;
    }

    /// <summary>Why a faces answer is invalid (an id not shown, a repeated id, more rows than faces), else null.</summary>
    public static string? FacesInvalid(JsonObject? fv, JsonArray blocks)
    {
        if (fv == null) return null;
        var shown = FaceOfImages(blocks).ToHashSet(); var rows = (fv["faces"] as JsonArray ?? []).OfType<JsonObject>().ToList(); var seen = new HashSet<int>();
        if (rows.Count > shown.Count) return $"{rows.Count} rows for {shown.Count} faces";
        foreach (var a in rows)
        {
            if (a["face"] is not JsonValue v || !v.TryGetValue<int>(out var k)) return "a row without a face number";
            if (!shown.Contains(k)) return $"face {k} was not shown";
            if (!seen.Add(k)) return $"face {k} answered twice";
        }
        return null;
    }

    public static string IFaces(JsonArray blocks)
    {
        var ftxt = string.Join("\n", blocks.Where(b => PyStr(b?["type"]) == "text").Select(b => PyStr(b?["text"])));
        int i = ftxt.IndexOf("## What to write", StringComparison.Ordinal);
        return IFacesHead + (i >= 0 ? ftxt[i..] : "Say which roster character each face is.") + "\nCall record_faces.\n";
    }

    public static string ICritic(JsonObject outs) =>
        "\n# The entry built from the data above\n" + Py(outs, true) +
        "\n# I.critic\nYou are the CRITIC of this entry. Judge it against H, R and C (and the transcript sections they came from): swapped who-did-what, a wrong premise, a misleading title, no or wrong lead, wrong villain flags, unfitting or missing premise tags, input that is not a whole drama. "
        + "Severity: high = a fact a viewer would see is wrong, or the input should not be described; medium = weak or incomplete; low = minor. Every problem names its step, field, what and times. rerun: the steps to run again. Call record_critique.\n";

    /// <summary>critic.json: the flag only (escalate when a high problem); it never changes the entry.</summary>
    public static JsonObject CriticDecision(JsonObject? cr)
    {
        if (cr == null) return new JsonObject { ["decision"] = "no answer" };
        var high = (cr["problems"] as JsonArray ?? []).Where(p => PyStr(p?["severity"]) == "high").ToList();
        return new JsonObject
        {
            ["decision"] = high.Count > 0 ? "escalate" : "pass", ["high"] = high.Count,
            ["steps"] = Arr(high.Select(p => PyStr(p?["step"])).Distinct().OrderBy(x => x, StringComparer.Ordinal)),
            ["verdict"] = cr["verdict"]?.DeepClone(), ["problems"] = cr["problems"]?.DeepClone(),
        };
    }

    /// <summary>fold_faces (0.13.171): the faces call answers by FACE id, one row per face; rows for ids not shown are ignored (no positional mapping). A tie keeps the window's pairing.</summary>
    public static JsonObject FoldFaces(JsonObject? fv, JsonArray blocks, JsonArray roster)
    {
        var shown = FaceOfImages(blocks).ToHashSet();
        var win = new Dictionary<int, string>();
        foreach (var c in roster.OfType<JsonObject>())
            foreach (var f in Strs(c["faces"])) if (int.TryParse(f.TrimStart('f'), out var fi)) win[fi] = PyStr(c["id"]);
        var votes = new SortedDictionary<int, List<JsonObject>>();
        foreach (var a in (fv?["faces"] as JsonArray ?? []).OfType<JsonObject>())
            if (a["face"] is JsonValue fvv && fvv.TryGetValue<int>(out var k) && shown.Contains(k))
                (votes.TryGetValue(k, out var l) ? l : votes[k] = []).Add(a);
        var faces = new JsonArray();
        foreach (var (f, vs) in votes)
        {
            var n = new Dictionary<string, int>(); var order = new List<string>();
            foreach (var a in vs) { var c = PyStr(a["c"]); if (!n.ContainsKey(c)) { n[c] = 0; order.Add(c); } n[c] += PyStr(a["sure"]) == "high" ? 2 : 1; }
            int top = n.Values.Max(); var best = order.Where(c => n[c] == top).ToList();
            var w = win.GetValueOrDefault(f);
            var pick = w != null && (best.Contains(w) || best.Count > 1) ? w : best[0];
            var vo = new JsonObject(); foreach (var c in order) vo[c] = n[c];
            faces.Add(new JsonObject
            {
                ["face"] = f, ["c"] = pick, ["votes"] = vo, ["window"] = w,
                ["times"] = Arr(vs.SelectMany(a => Strs(a["times"])).Distinct().OrderBy(x => x, StringComparer.Ordinal).Take(4)),
                ["looks"] = vs.Select(a => a["looks"]).FirstOrDefault(l => l is JsonObject)?.DeepClone(),
                ["mixed"] = vs.Any(a => a["mixed"] is JsonValue mv && mv.TryGetValue<bool>(out var mb) && mb),
                ["portrait"] = vs.Select(a => a["portrait"]).FirstOrDefault(p => p is JsonValue)?.DeepClone(),
                ["portraitWhy"] = vs.Select(a => a["portraitWhy"]).FirstOrDefault(p => p is JsonValue)?.DeepClone(),
                ["unfit"] = new JsonArray(vs.SelectMany(a => a["unfit"] as JsonArray ?? []).OfType<JsonValue>().Select(x => x.TryGetValue<int>(out var u) ? (int?)u : null).OfType<int>().Distinct().OrderBy(x => x).Select(x => (JsonNode?)x).ToArray()),
            });
        }
        return new JsonObject { ["faces"] = faces, ["perImage"] = fv?["faces"]?.DeepClone() };
    }

    /// <summary>
    /// 0.13.174 portrait pick guards, by code, on the folded faces: n[face] = that face's candidate count (no entry: no sheet was sent, the pick is dropped). A number outside 0..n-1 is dropped;
    /// a portrait also in unfit is dropped. Each face gets pickAsked and, when something was dropped, pickDropped (why). Returns one note per drop.
    /// </summary>
    public static List<string> GuardPicks(JsonObject fold, IReadOnlyDictionary<int, int> n, IReadOnlyDictionary<int, IReadOnlyList<int>>? pref = null)
    {
        var notes = new List<string>();
        foreach (var f in (fold["faces"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (f["face"] is not JsonValue fv || !fv.TryGetValue<int>(out var face)) continue;
            var asked = n.TryGetValue(face, out var cnt) && cnt > 0; f["pickAsked"] = asked;
            var why = new List<string>();
            var unfit = (f["unfit"] as JsonArray ?? []).Select(x => x is JsonValue v && v.TryGetValue<int>(out var u) ? (int?)u : null).OfType<int>().ToList();
            var keep = unfit.Where(u => asked && u >= 0 && u < cnt).Distinct().OrderBy(u => u).ToList();
            if (keep.Count < unfit.Count) why.Add($"unfit {string.Join(",", unfit.Except(keep))} outside 0..{cnt - 1}");
            f["unfit"] = new JsonArray(keep.Select(u => (JsonNode?)u).ToArray());
            if (f["portrait"] is JsonValue pv && pv.TryGetValue<int>(out var p))
            {
                if (!asked) { why.Add($"portrait {p}: no sheet was sent"); f["portrait"] = null; }
                else if (p < 0 || p >= cnt) { why.Add($"portrait {p} outside 0..{cnt - 1}"); f["portrait"] = null; }
                else if (keep.Contains(p))
                {   // 0.13.171 guard (owner 2026-12-09): a pick in unfit while some tile is not -> the best-scoring tile that is not unfit (sheet numbers run in face-match order)
                    var alt = (pref != null && pref.TryGetValue(face, out var po) ? po : Enumerable.Range(0, cnt).ToList()).FirstOrDefault(i => i >= 0 && i < cnt && !keep.Contains(i), -1);
                    if (alt >= 0) { why.Add($"portrait {p} is also unfit; took {alt}, the best-matching tile not unfit"); f["portrait"] = alt; }
                    else { why.Add($"portrait {p} is also unfit"); f["portrait"] = null; }
                }
            }
            else f["portrait"] = null;
            if (why.Count > 0) { f["pickDropped"] = string.Join("; ", why); notes.Add($"face {face}: {f["pickDropped"]}"); }
        }
        return notes;
    }

    /// <summary>0.13.174: the candidate sheet with each tile's number drawn in its top-left corner, shrunk to width px (the stored sheet: 4 columns of 160x200 tiles, 4 px gaps). Returns the JPEG.</summary>
    public static byte[] NumberedSheet(byte[] sheetJpeg, int count, int width, int cols = 4, int tileW = 160, int tileH = 200, int gap = 4)
    {
        var im = Imaging.DecodeJpeg(sheetJpeg);
        for (int k = 0; k < count; k++) SheetCommand.DrawText(im, gap + k % cols * (tileW + gap), gap + k / cols * (tileH + gap), k.ToString(), 4);
        var w = Math.Min(width, im.W); var h = (int)Math.Round(im.H * (double)w / im.W);
        return Imaging.EncodeJpeg(w == im.W ? im : Imaging.Resize(im, w, h), 80);
    }

    // ---- the fix-up step (opus_cli_trial.py arm F) ----

    public const string FixRules = "The lines do not say who speaks: work it out from the exchange (a name in a line is usually the person spoken TO). Before you write a claim, make sure who says and does what in the lines it rests on. "
        + "An on-screen row names who is VISIBLE, not who speaks: the speaker is often, not always, on screen, and the camera may show the listener. Use the rows to check who says and does what.\n";

    /// <summary>The fix-up prompt: cast with face ids, the whole transcript with face rows, the numbered claims, then the instructions.</summary>
    public static string FixupPrompt(JsonArray roster, IReadOnlyList<Row> rows, JsonArray claims)
    {
        var cast = string.Join("\n", roster.OfType<JsonObject>().Select(c => $"{PyStr(c["id"])} {PyStr(c["en"])} ({PyStr(c["zh"])}) faces={PyRepr(Truthy(c["faces"]) ? c["faces"] : new JsonArray())}: {PyStr(c["who"])}"));
        var data = $"# Cast (character id, name, face ids, who)\n{cast}\n\n# Transcript ('[time] Chinese | English'; '(on screen: f3)' rows say which faces are visible from then on)\n{string.Join("\n", rows.Select(r => r.Text))}\n";
        var lst = string.Join("\n", claims.Select((c, i) => $"{i + 1}. [{string.Join(", ", Strs(c?["times"]))}] {PyStr(c?["claim"])}"));
        return data + $"\n# Claims written about this drama ({claims.Count})\n{lst}\n\n# Instructions\nCheck every claim above against the lines at and around its times. " + FixRules
            + "List ONLY the claims that need a change: action \"replace\" with the corrected claim (same rules: FULL names as the cast writes them; `times` 1 to 3 times copied exactly from the transcript) "
            + "when who did what to whom, what was said or what happened is wrong; action \"delete\" (claim null, times []) when the event did not happen. Do not change a claim only for style, "
            + "length or missing detail. `why`: one or two sentences citing transcript times. Leave correct claims out. "
            + "Then `roster`: corrections to the Cast above that the lines show, each {c: the character id, field: \"name\" (the English name), \"alias\" (one more name or title to add) or \"who\" (who the character is), to: the new value, why citing transcript times, times}; "
            + "field \"same\" (to: the id of the character this one is the same person as; why citing times) when two entries are one person (a title, nickname or married name listed as a second character); "
            + "never remove a character except by saying who it is the same person as, and never change face ids; empty when the cast is right. Answer with one call to record_fixes.\n";
    }

    public const int TimeGuardSeconds = 120;

    /// <summary>
    /// Applies record_fixes to the writer's claims. A fix naming a claim that does not exist is dropped and logged; a delete needs a non-empty why; a replacement whose times are not all
    /// within 120 s of the original claim's times keeps the corrected text with the ORIGINAL times (timesKept); a replacement without text is not applied.
    /// Returns the fixed claims and the fix list as applied (each fix with applied, and why not when it was not).
    /// </summary>
    public static (JsonArray Fixed, JsonArray Fixes, List<string> Log) ApplyFixes(JsonArray claims, JsonArray? fixes)
    {
        var log = new List<string>(); var listed = new JsonArray(); var byN = new Dictionary<int, JsonObject>();
        foreach (var fn in fixes ?? [])
        {
            if (fn is not JsonObject f) continue;
            var rec = (JsonObject)f.DeepClone(); listed.Add(rec);
            int n = f["n"] is JsonValue nv && nv.TryGetValue<int>(out var ni) ? ni : -1;
            var action = PyStr(f["action"]);
            string? not = null;
            if (n < 1 || n > claims.Count) not = $"no claim {n} (there are {claims.Count})";
            else if (byN.ContainsKey(n)) not = $"a second fix for claim {n}";
            else if (action == "delete" && string.IsNullOrWhiteSpace(f["why"] is JsonValue wv && wv.TryGetValue<string>(out var w) ? w : null)) not = "a delete without why";
            else if (action == "replace" && string.IsNullOrWhiteSpace(f["claim"] is JsonValue cv && cv.TryGetValue<string>(out var ct) ? ct : null)) not = "a replace without a claim";
            else if (action is not ("replace" or "delete")) not = $"unknown action '{action}'";
            if (not != null) { rec["applied"] = false; rec["dropped"] = not; log.Add($"fix {n}: dropped: {not}"); continue; }
            rec["applied"] = true; byN[n] = rec;
            if (action == "replace")
            {
                var orig = Strs(claims[n - 1]?["times"]).Where(IsClock).Select(Secs).ToList();
                var nt = Strs(f["times"]).ToList();
                bool ok = nt.Count > 0 && orig.Count > 0 && nt.All(t => IsClock(t) && orig.Any(o => Math.Abs(Secs(t) - o) <= TimeGuardSeconds));
                if (!ok) { rec["timesKept"] = true; log.Add($"fix {n}: times [{string.Join(", ", nt)}] not within {TimeGuardSeconds} s of [{string.Join(", ", Strs(claims[n - 1]?["times"]))}]: original times kept"); }
            }
        }
        var res = new JsonArray();
        for (int n = 1; n <= claims.Count; n++)
        {
            var c = (JsonObject)claims[n - 1]!.DeepClone();
            if (byN.TryGetValue(n, out var f))
            {
                if (PyStr(f["action"]) == "delete") continue;
                c["claim"] = PyStr(f["claim"]);
                if (f["timesKept"] is null) c["times"] = f["times"]!.DeepClone();
                c["fixed"] = n;
            }
            res.Add(c);
        }
        return (res, listed, log);
    }

    /// <summary>
    /// Applies the fix-up's roster corrections (owner 2026-12-08) to the roster and to every window record's entry for that character. Guard: a correction may only set the English name,
    /// add one alias, or set who; it never removes a character, an alias or a face pairing. One naming an unknown character id, another field, an empty value, an empty why or a time
    /// that is not a clock is dropped and logged; a name equal to another character's name is dropped (it would merge two people).
    /// </summary>
    public static (JsonArray Roster, JsonArray Listed, List<string> Log) ApplyRosterFixes(JsonArray roster, IReadOnlyList<JsonObject> windows, JsonArray? fixes, Dictionary<string, string>? gone = null)
    {
        gone ??= new();
        var log = new List<string>(); var listed = new JsonArray(); var res = (JsonArray)roster.DeepClone();
        var byId = res.OfType<JsonObject>().GroupBy(c => PyStr(c["id"])).ToDictionary(g => g.Key, g => g.First());
        // 0.13.173: every same row first, then name/alias/who against the roster as it stands after the merges (a rename to the name of the entry being merged in is not "another character's name")
        var all = (fixes ?? []).OfType<JsonObject>().ToList();
        var recs = all.Select(f => (JsonObject)f.DeepClone()).ToList();
        foreach (var rec in recs) listed.Add(rec);
        foreach (var (f, rec) in all.Zip(recs).OrderBy(p => PyStr(p.First["field"]) == "same" ? 0 : 1))
        {
            string id = PyStr(f["c"]), field = PyStr(f["field"]), to = PyStr(f["to"]).Trim(), why = PyStr(f["why"]).Trim();
            string? not = null;
            if (field == "same")
            {   // D4: the fix-up says c is the same person as to: c is dropped into to, by the windows' merge code and guards
                not = MergeSame(res, gone, to, id, why, Strs(f["times"]), windows);
                rec["applied"] = not == null; if (not != null) { rec["dropped"] = not; log.Add($"roster {id} same as {to}: dropped: {not}"); }
                byId = res.OfType<JsonObject>().GroupBy(c => PyStr(c["id"])).ToDictionary(g => g.Key, g => g.First());
                continue;
            }
            id = Redirect(gone, id)!;
            if (!byId.TryGetValue(id, out var ch)) not = $"no character {id}";
            else if (field is not ("name" or "alias" or "who")) not = $"field '{field}' (only name, alias, who, same)";
            else if (to.Length == 0 || to is "null" or "None") not = "an empty value (a correction never deletes)";
            else if (why.Length == 0) not = "no why";
            else if (Strs(f["times"]).Any(t => !IsClock(t))) not = "a time that is not a clock";
            else if (field == "name" && byId.Any(kv => kv.Key != id && string.Equals(PyStr(kv.Value["en"]), to, StringComparison.OrdinalIgnoreCase))) not = $"'{to}' is another character's name";
            if (not != null) { rec["applied"] = false; rec["dropped"] = not; log.Add($"roster {id} {field}: dropped: {not}"); continue; }
            rec["was"] = field switch { "name" => ch!["en"]?.DeepClone(), "who" => ch!["who"]?.DeepClone(), _ => null };
            rec["applied"] = true;
            foreach (var c in res.OfType<JsonObject>().Concat(windows.SelectMany(w => (w["characters"] as JsonArray ?? []).OfType<JsonObject>())).Where(c => PyStr(c["id"]) == id))
                switch (field)
                {
                    case "name":
                        c["en"] = to;   // a name it already carried as an alt becomes the main one
                        if (c["alt"] is JsonArray oa) foreach (var x in oa.Where(x => string.Equals(PyStr(x), to, StringComparison.OrdinalIgnoreCase)).ToList()) oa.Remove(x);
                        break;
                    case "who": c["who"] = to; break;
                    default:
                        var alt = c["alt"] as JsonArray ?? (JsonArray)(c["alt"] = new JsonArray());
                        if (!alt.Any(x => string.Equals(PyStr(x), to, StringComparison.OrdinalIgnoreCase))) alt.Add(to);
                        break;
                }
        }
        return (res, listed, log);
    }

    // ---- Python's json.dumps(ensure_ascii=False, sort_keys) and str()/repr() of the few values the prompts print ----

    public static string PyStr(JsonNode? n) => n switch
    {
        null => "None",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "True" : "False",
        _ => n.ToJsonString(),
    };

    static string PyRepr(JsonNode? n) => n is JsonArray a ? "[" + string.Join(", ", a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Contains('\'') && !s.Contains('"') ? "\"" + s + "\"" : "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'") : PyStr(x))) + "]" : PyStr(n);

    public static string Py(JsonNode? n, bool sortKeys)
    {
        var sb = new StringBuilder(); Write(sb, n, sortKeys); return sb.ToString();
    }

    static void Write(StringBuilder sb, JsonNode? n, bool sort)
    {
        switch (n)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                sb.Append('{'); bool first = true;
                foreach (var (k, v) in sort ? o.OrderBy(kv => kv.Key, StringComparer.Ordinal) : o.AsEnumerable())
                {
                    if (!first) sb.Append(", "); first = false;
                    Str(sb, k); sb.Append(": "); Write(sb, v, sort);
                }
                sb.Append('}'); break;
            case JsonArray a:
                sb.Append('[');
                for (int i = 0; i < a.Count; i++) { if (i > 0) sb.Append(", "); Write(sb, a[i], sort); }
                sb.Append(']'); break;
            case JsonValue v:
                if (v.TryGetValue<string>(out var s)) Str(sb, s);
                else if (v.TryGetValue<bool>(out var b)) sb.Append(b ? "true" : "false");
                else sb.Append(v.ToJsonString());
                break;
        }
    }

    static void Str(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default: if (ch < 0x20) sb.Append($"\\u{(int)ch:x4}"); else sb.Append(ch); break;
            }
        }
        sb.Append('"');
    }
}
