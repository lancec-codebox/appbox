using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// Face pairing v1 (owner, 2026-12-19): the model names people and offers up to 3 candidate faces per character; CODE excludes by hard evidence, scores what is left and picks.
/// <list type="number">
/// <item>Exclusions per (character, face), each recorded with its reason: looks gender or age contradict the roster; the face is on screen well before the character's first story time or after the last (tolerance, share of its samples);
/// a mixed cluster; the face's samples sit inside another character's own moments far more than this one's; another character holds it with stronger evidence.</item>
/// <item>Score: lift = the share of the character's evidence moments (+-Window) with the face on screen, minus the face's base rate over the drama. Model candidates: listed order breaks ties only. One face per character, strongest pairs first.</item>
/// <item>Soft prior: the POV lead's face should be the most-seen face unless its lift is negative; a mismatch is a problem row, never a swap. Screen time is not a rule otherwise.</item>
/// <item>Alias: two characters whose best surviving face is the same cluster and whose spans do not conflict: a model call (<see cref="Input.Confirm"/>) asks "same person under two names?".</item>
/// </list>
/// </summary>
public static class FacePairer
{
    public const string Version = "pairer v2";

    public sealed record Settings(int Window = 120, double TimeTolerance = 180, double TimeShare = 0.10, double AddressRatio = 3, int AddressMin = 8,
        double TieBand = 0.03, double MinLift = 0.10, int MinHits = 3, double AgeGap = 25, double SpanConflict = 0.6, int Grid = 30, int TimeMinMoments = 5, double ShrinkK = 6,
        double LeadLift = 0.25, double HoldGap = 0.2, double SoftLift = 0.25);

    public sealed record Candidate(int Face, string? Why = null);
    public sealed record AliasQuestion(string KeepId, string KeepName, string DropId, string DropName, int Face, string Looks, IReadOnlyList<string> KeepClaims, IReadOnlyList<string> DropClaims)
    {
        /// <summary>The drama's plot outline, both characters' cast descriptions and how much of each one's moments the face covers (v2: the model gets them all).</summary>
        public string Plot { get; init; } = ""; public string KeepWho { get; init; } = ""; public string DropWho { get; init; } = ""; public string Evidence { get; init; } = "";
        /// <summary>The model's one-line reason (set by the asker); a yes without one counts as no.</summary>
        public string? Why { get; set; }
        /// <summary>Owner, 2026-12-20: the third answer, "same face, different people" (face-swap, disguise, possession, twins): the one-face-one-character rule is lifted for the pair. Set only with a one-line reason that quotes the outline or a claim.</summary>
        public bool Shared { get; set; }
    }

    public static string AliasPrompt(AliasQuestion q) =>
        "Two names from the roster of ONE Chinese short drama have the same best-matching face cluster on screen. Decide whether they are the same person under two names (a disguise, a title, a nickname, a later reveal) or two different people.\n\n"
        + (q.Plot.Length > 0 ? "Plot outline:\n" + (q.Plot.Length > 3000 ? q.Plot[..3000] + " ..." : q.Plot) + "\n\n" : "")
        + $"Name A: {q.KeepName} ({q.KeepId}); cast description: {(q.KeepWho.Length > 0 ? q.KeepWho : "(none)")}\nClaims naming A:\n" + (q.KeepClaims.Count > 0 ? string.Join("\n", q.KeepClaims.Select(c => "- " + c)) : "- (none)")
        + $"\n\nName B: {q.DropName} ({q.DropId}); cast description: {(q.DropWho.Length > 0 ? q.DropWho : "(none)")}\nClaims naming B:\n" + (q.DropClaims.Count > 0 ? string.Join("\n", q.DropClaims.Select(c => "- " + c)) : "- (none)")
        + $"\n\nThe same face (cluster {q.Face}, looks: {q.Looks}) carries both characters' moments: {q.Evidence}\n\nAre A and B the same person under two names (disguise, title, nickname)? Call record_alias with ONE of three answers: (1) same = true when they are one person under two names, why = one line giving the reason; (2) same = false when they are two people with their own faces; (3) same = false and shared = true when they are two different people who share ONE face on screen (a face-swap, a disguise or face-changing technique, possession, twins played by one actor), why = one line that QUOTES the outline or a claim above (at least four words in a row, copied) saying so.";

    /// <summary>True when the reason quotes the outline or one of the claims: four words in a row (case and punctuation ignored) that occur in the source text.</summary>
    public static bool Quotes(string why, AliasQuestion q)
    {
        static string[] W(string s) => System.Text.RegularExpressions.Regex.Matches(s.ToLowerInvariant(), @"[\p{L}\p{N}']+").Select(m => m.Value).ToArray();
        var w = W(why); if (w.Length < 4) return false;
        var src = " " + string.Join(" ", W(q.Plot + " " + string.Join(" ", q.KeepClaims) + " " + string.Join(" ", q.DropClaims) + " " + q.KeepWho + " " + q.DropWho)) + " ";
        for (int i = 0; i + 4 <= w.Length; i++) if (src.Contains(" " + string.Join(" ", w[i..(i + 4)]) + " ")) return true;
        return false;
    }

    /// <summary>The model's verdict: yes only with a one-line reason.</summary>
    public static bool? AliasVerdict(JsonNode? answer, AliasQuestion q)
    {
        if (answer?["same"] is not JsonValue v || !v.TryGetValue<bool>(out var b)) return null;
        q.Why = S(answer["why"]).Trim();
        q.Shared = !b && answer["shared"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb && Quotes(q.Why, q);
        return b && q.Why.Length == 0 ? false : b;
    }

    /// <summary>Everything one drama gives the pairer. Roster: id, en, aliases, alt, who, times. Claims: {claim, times}. Cast: {c, role}. Samples: face -> sample seconds (main clusters).</summary>
    public sealed class Input
    {
        public required JsonArray Roster { get; init; }
        public required JsonArray Claims { get; init; }
        public required JsonArray Cast { get; init; }
        public required IReadOnlyDictionary<int, List<double>> Samples { get; init; }
        public IReadOnlyDictionary<int, JsonObject> Looks { get; init; } = new Dictionary<int, JsonObject>();
        public ISet<int> Mixed { get; init; } = new HashSet<int>();
        /// <summary>Per character id: the model's candidate faces, best first (at most 3 are read).</summary>
        public IReadOnlyDictionary<string, List<Candidate>> Candidates { get; init; } = new Dictionary<string, List<Candidate>>();
        /// <summary>"female-pov" or "male-pov", when the tags say so.</summary>
        public string? Pov { get; init; }
        /// <summary>The drama's plot outline, for the alias question.</summary>
        public string Plot { get; init; } = "";
        /// <summary>The faces each character holds today (for the before/after view only).</summary>
        public IReadOnlyDictionary<string, List<int>> Current { get; init; } = new Dictionary<string, List<int>>();
        /// <summary>Asks the model whether two characters are one person; null = not answered (counts as no).</summary>
        public Func<AliasQuestion, bool?>? Confirm { get; init; }
        public Settings Settings { get; init; } = new();
    }

    public sealed record Exclusion(int Face, string Reason);
    public sealed class Pick
    {
        public required string C { get; init; }
        public string Name { get; set; } = "";
        public int? Face { get; set; }
        public double? Lift { get; set; }
        public string Status { get; set; } = "unpaired";   // paired | merged | unpaired
        public List<Exclusion> Excluded { get; } = [];
        public List<Candidate> Candidates { get; } = [];
        public List<(int Face, double Lift, double Share, int Hits)> Scored { get; } = [];
        public int Moments { get; set; }
        public string? Note { get; set; }
        /// <summary>v2: the stored face was kept (or replaced) by the stored-face rules, not by the plain evidence pass.</summary>
        public bool Kept { get; set; }
        /// <summary>Owner, 2026-12-20: faces this character holds besides <see cref="Face"/> (the lead's own original face, kept as a secondary face when the primary is a face shared with another character).</summary>
        public List<int> Also { get; } = [];
        /// <summary>The primary face is shared with another character (the third alias answer).</summary>
        public bool Shared { get; set; }
    }
    public sealed record Merge(string Keep, string Drop, int Face, string KeepName, string DropName);
    public sealed class Result
    {
        public Dictionary<string, Pick> Picks { get; } = [];
        public List<Merge> Merges { get; } = [];
        public List<JsonObject> Problems { get; } = [];
        public List<JsonObject> AliasQuestions { get; } = [];
        public Dictionary<int, double> Base { get; } = [];
        public int? MostSeen { get; set; }
        /// <summary>face -> character id the pairing gives it to (merged drops excluded).</summary>
        public Dictionary<int, string> Owner { get { var d = new Dictionary<int, string>(); foreach (var p in Picks.Values.Where(p => p.Face != null && p.Status == "paired").OrderBy(p => p.Shared ? 1 : 0)) d[p.Face!.Value] = p.C; return d; } }

        public JsonObject ToJson(Input inp)
        {
            var ch = new JsonArray();
            foreach (var p in Picks.Values)
                ch.Add(new JsonObject
                {
                    ["c"] = p.C, ["name"] = p.Name, ["face"] = p.Face, ["lift"] = p.Lift == null ? null : Math.Round(p.Lift.Value, 3), ["status"] = p.Status, ["moments"] = p.Moments, ["note"] = p.Note, ["also"] = p.Also.Count == 0 ? null : new JsonArray(p.Also.Select(a => (JsonNode?)a).ToArray()), ["shared"] = p.Shared ? true : null,
                    ["before"] = new JsonArray((inp.Current.GetValueOrDefault(p.C) ?? []).Select(f => (JsonNode?)f).ToArray()),
                    ["excluded"] = new JsonArray(p.Excluded.Select(e => (JsonNode?)new JsonObject { ["face"] = e.Face, ["reason"] = e.Reason }).ToArray()),
                    ["candidates"] = new JsonArray(p.Candidates.Select(e => (JsonNode?)new JsonObject { ["face"] = e.Face, ["why"] = e.Why }).ToArray()),
                    ["scored"] = new JsonArray(p.Scored.Take(6).Select(s => (JsonNode?)new JsonObject { ["face"] = s.Face, ["lift"] = Math.Round(s.Lift, 3), ["share"] = Math.Round(s.Share, 3), ["hits"] = s.Hits }).ToArray()),
                });
            return new JsonObject
            {
                ["version"] = Version, ["window"] = inp.Settings.Window, ["pov"] = inp.Pov, ["mostSeen"] = MostSeen,
                ["faces"] = new JsonObject(inp.Samples.OrderBy(k => k.Key).Select(k => KeyValuePair.Create(k.Key.ToString(), (JsonNode?)new JsonObject
                    { ["samples"] = k.Value.Count, ["base"] = Math.Round(Base.GetValueOrDefault(k.Key), 3), ["looks"] = inp.Looks.GetValueOrDefault(k.Key)?.DeepClone(), ["mixed"] = inp.Mixed.Contains(k.Key) }))),
                ["characters"] = ch,
                ["merges"] = new JsonArray(Merges.Select(m => (JsonNode?)new JsonObject { ["keep"] = m.Keep, ["drop"] = m.Drop, ["face"] = m.Face, ["keepName"] = m.KeepName, ["dropName"] = m.DropName }).ToArray()),
                ["aliasQuestions"] = new JsonArray(AliasQuestions.Select(q => (JsonNode?)q.DeepClone()).ToArray()),
                ["problems"] = new JsonArray(Problems.Select(q => (JsonNode?)q.DeepClone()).ToArray()),
            };
        }
    }

    static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    // ---- looks / roster gender and age ----
    static readonly Regex Fem = new(@"\b(she|her|hers|woman|girl|female|mother|wife|daughter|queen|princess|lady|miss|sister|aunt|concubine|empress|maid|madam)\b", RegexOptions.IgnoreCase);
    static readonly Regex Mal = new(@"\b(he|his|him|man|boy|male|father|husband|son|king|prince|lord|brother|uncle|emperor|eunuch|general|master)\b", RegexOptions.IgnoreCase);

    public static string? RosterGender(JsonObject? c, string? role)
    {
        if (c == null) return null;
        if (RoleLabels.Hint(c["gender"]) is { } hint) return hint;   // 2026-12-21: the private hint on the roster row / cast row
        if (RoleLabels.LegacyGender(role) is { } lg) return lg;   // an entry from before the roles were ungendered: the old label says the gender; the who-text may be about someone else
        var text = S(c["who"]) + " " + S(c["gender"]);
        int f = Fem.Matches(text).Count, m = Mal.Matches(text).Count;
        if (role != null) { if (role.Contains("female")) f += 3; else if (role.Contains("male")) m += 3; }
        if (f > 0 && (m == 0 || f >= 3 * m)) return "f";
        if (m > 0 && (f == 0 || m >= 3 * f)) return "m";
        return null;
    }

    public static string? LooksGender(JsonObject? l)
    {
        var g = S(l?["gender"]).Trim().ToLowerInvariant();
        if (g.Length == 0 || g.Contains("mixed") || g.Contains("unknown") || g.Contains("unsure")) return null;
        if (g.StartsWith("w") || g.StartsWith("f") || g.StartsWith("girl")) return "f";
        if (g.StartsWith("m") || g.StartsWith("b")) return "m";
        return null;
    }

    static double? AgeIn(string t)
    {
        t = t.ToLowerInvariant();
        if (Regex.Match(t, @"(\d{1,2})\s*(?:-|to)\s*(\d{1,2})") is { Success: true } r) return (double.Parse(r.Groups[1].Value) + double.Parse(r.Groups[2].Value)) / 2;
        if (Regex.Match(t, @"(\d{1,2})\s*(?:-year|\s*years?|s\b|\b)") is { Success: true } d && int.Parse(d.Groups[1].Value) >= 3) return int.Parse(d.Groups[1].Value) + (d.Value.Contains('s') && !d.Value.Contains("year") ? 5 : 0);
        if (Regex.IsMatch(t, @"middle|mid-aged")) return 50;
        if (Regex.IsMatch(t, @"elder|old (man|woman|lady)|grandm|grandf|aged|senior")) return 70;
        if (Regex.IsMatch(t, @"teen")) return 16;
        if (Regex.IsMatch(t, @"child|little (boy|girl)|kid|toddler|infant")) return 8;
        if (Regex.IsMatch(t, @"young")) return 25;
        return null;
    }
    public static double? LooksAge(JsonObject? l) => S(l?["age"]) is { Length: > 0 } a ? AgeIn(a) : null;
    public static double? RosterAge(JsonObject? c) => c == null ? null : Regex.Match(S(c["who"]), @"\b(\d{1,2})[- ]year[- ]old|\baged (\d{1,2})\b|\bin (?:his|her) (\d)0s\b", RegexOptions.IgnoreCase) is { Success: true } m
        ? (m.Groups[1].Success ? double.Parse(m.Groups[1].Value) : m.Groups[2].Success ? double.Parse(m.Groups[2].Value) : double.Parse(m.Groups[3].Value) * 10 + 5)
        : null;   // keywords (elderly, child) in a who-text often describe someone else: only an explicit number counts

    // ---- screen ----
    static bool Near(List<double> sorted, double t, double w)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi) { int mid = (lo + hi) / 2; if (sorted[mid] < t - w) lo = mid + 1; else hi = mid; }
        return lo < sorted.Count && sorted[lo] <= t + w;
    }

    static string Clock(double s) { var i = (int)s; return $"{i / 3600}:{i / 60 % 60:D2}:{i % 60:D2}"; }

    sealed class Ch
    {
        public required string Id; public required JsonObject Node; public List<string> Names = []; public string Role = ""; public List<int> Moments = [];
        public string? Gender; public double? Age; public string Name = "";
    }

    public static Result Pair(Input inp)
    {
        var st = inp.Settings; var res = new Result();
        var samples = inp.Samples.Where(k => k.Value.Count > 0).ToDictionary(k => k.Key, k => k.Value.OrderBy(x => x).ToList());
        var faces = samples.Keys.OrderBy(x => x).ToList();
        var roster = inp.Roster.OfType<JsonObject>().GroupBy(c => S(c["id"])).ToDictionary(g => g.Key, g => g.First());
        var roles = inp.Cast.OfType<JsonObject>().GroupBy(c => S(c["c"])).ToDictionary(g => g.Key, g => S(g.First()["role"]));
        var hints = inp.Cast.OfType<JsonObject>().GroupBy(c => S(c["c"])).ToDictionary(g => g.Key, g => RoleLabels.Hint(g.First()["gender"]));
          var ids = roles.Keys.Concat(inp.Candidates.Keys).Where(roster.ContainsKey).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var chars = ids.Select(id => new Ch { Id = id, Node = roster[id], Role = roles.GetValueOrDefault(id) ?? "", Moments = RawMoments(roster[id], inp.Claims), Name = S(roster[id]["en"]) }).ToList();
        foreach (var c in chars) { c.Gender = hints.GetValueOrDefault(c.Id) ?? RosterGender(c.Node, c.Role); c.Age = RosterAge(c.Node); c.Names = NamesOf(c.Node); }
        if (faces.Count == 0 || chars.Count == 0) { foreach (var c in chars) res.Picks[c.Id] = new Pick { C = c.Id, Name = c.Name, Moments = c.Moments.Count }; return res; }

        // base rate: the share of a grid over the drama with the face on screen within the window
        double end = samples.Values.Max(v => v[^1]); var grid = new List<double>(); for (double t = 0; t <= end; t += st.Grid) grid.Add(t);
        foreach (var f in faces) res.Base[f] = grid.Count(t => Near(samples[f], t, st.Window)) / (double)grid.Count;
        res.MostSeen = faces.OrderByDescending(f => samples[f].Count).ThenBy(f => f).First();

        int Hits(Ch c, int f) => c.Moments.Count(m => Near(samples[f], m, st.Window));
        double Share(Ch c, int f) => c.Moments.Count == 0 ? 0 : Hits(c, f) / (double)c.Moments.Count;
        double Lift(Ch c, int f) => Share(c, f) - res.Base[f];
        // coverage: the share of the drama's timeline within the window of a character's moments; a character mentioned everywhere has high share on every face
        var cov = chars.ToDictionary(c => c.Id, c => Math.Max(0.03, grid.Count(t => c.Moments.Any(m => Math.Abs(m - t) <= st.Window)) / (double)grid.Count));
        double Rel(Ch c, int f) => Share(c, f) / cov[c.Id];
        // evidence strength: a lift from 3 moments is not worth one from 30 (shrunk toward 0 by ShrinkK moments)
        double Score(Ch c, int f) => Lift(c, f) * c.Moments.Count / (c.Moments.Count + st.ShrinkK);

        var picks = chars.ToDictionary(c => c.Id, c => new Pick { C = c.Id, Name = c.Name, Moments = c.Moments.Count });
        foreach (var c in chars)
            foreach (var cd in (inp.Candidates.GetValueOrDefault(c.Id) ?? []).Take(3)) picks[c.Id].Candidates.Add(cd);

        // 1. hard exclusions
        var alive = new Dictionary<string, List<int>>(); var lateOnly = new Dictionary<string, List<int>>();
        var soft = new Dictionary<(string, int), string>(); var timeNote = new Dictionary<(string, int), string>();   // v2: looks gender/age are soft signals, the clock is a note
        bool IsStored(string id, int f) => inp.Current.TryGetValue(id, out var cl) && cl.Contains(f);
        foreach (var c in chars)
        {
            var ok = new List<int>(); var p = picks[c.Id];
            foreach (var f in faces)
            {
                string? why = null; bool timeOnly = false; var look = inp.Looks.GetValueOrDefault(f); var s = samples[f];
                if (inp.Mixed.Contains(f)) why = "cluster is mixed (more than one person)";
                if (why == null && c.Gender != null && LooksGender(look) is { } lg && lg != c.Gender) soft[(c.Id, f)] = $"looks {S(look?["gender"])} but roster says {(c.Gender == "f" ? "female" : "male")}";
                else if (why == null && c.Age is { } ra && LooksAge(look) is { } la && Math.Abs(ra - la) >= st.AgeGap) soft[(c.Id, f)] = $"looks {S(look?["age"])} but roster says about {ra:0}";
                if (why == null && c.Moments.Count >= st.TimeMinMoments)
                {
                    double first = c.Moments[0], last = c.Moments[^1];
                    int before = s.Count(t => t < first - st.TimeTolerance), after = s.Count(t => t > last + st.TimeTolerance);
                    if (before >= st.TimeShare * s.Count && before > 0) { timeNote[(c.Id, f)] = $"on screen {before} of {s.Count} samples before the character's first story time {Clock(first)} (tolerance {st.TimeTolerance:0} s); claims are sparse, so this is when the character was first named"; timeOnly = true; }
                    else if (after >= st.TimeShare * s.Count && after > 0) { timeNote[(c.Id, f)] = $"on screen {after} of {s.Count} samples after the character's last story time {Clock(last)} (tolerance {st.TimeTolerance:0} s); note only"; timeOnly = true; }
                }
                if (why == null && c.Moments.Count > 0 && !IsStored(c.Id, f))   // v2: never a stored face. A character with no evidence moments of its own has nothing to compare with
                {
                    var mine = Share(c, f);
                    foreach (var o in chars)
                    {
                        if (o.Id == c.Id) continue;
                        int oh = Hits(o, f);
                        if (oh >= st.AddressMin && Share(o, f) >= st.AddressRatio * Math.Max(mine, 1e-9)) { why = $"on screen during {o.Id} {o.Name}'s moments ({oh} of {o.Moments.Count}, share {Share(o, f):0.00}) far more than during this character's ({Hits(c, f)} of {c.Moments.Count}, share {mine:0.00})"; break; }
                    }
                }
                if (timeOnly) (lateOnly.TryGetValue(c.Id, out var lo2) ? lo2 : lateOnly[c.Id] = []).Add(f);
                if (why != null) p.Excluded.Add(new Exclusion(f, why)); else ok.Add(f);
            }
            alive[c.Id] = ok;
            foreach (var f in ok) p.Scored.Add((f, Score(c, f), Share(c, f), Hits(c, f)));
            p.Scored.Sort((a, b) => b.Lift.CompareTo(a.Lift));
        }

        // 2. eligible pairs: lift, with the model's order as the tiebreaker only
        int CandIdx(string id, int f) { var l = picks[id].Candidates; for (int i = 0; i < l.Count; i++) if (l[i].Face == f) return i; return 99; }
        var pairs = new List<(Ch C, int Face, double Lift, int Idx, int Hits)>();
        foreach (var c in chars)
            foreach (var f in alive[c.Id])
            {
                double lift = Lift(c, f); int idx = CandIdx(c.Id, f); int h = Hits(c, f);
                bool listed = idx < 99;
                if (c.Moments.Count == 0) { if (listed) pairs.Add((c, f, 0, idx, 0)); continue; }   // no evidence moments: only a face the model offered, at lift 0
                if (lift >= st.MinLift && h >= st.MinHits || listed && lift >= 0 || lift >= -0.02 && h >= 2 * st.MinHits && c.Moments.Count >= st.TimeMinMoments && Share(c, f) >= 0.8) pairs.Add((c, f, Score(c, f), idx, h));
            }
        // 3. soft prior (in the scoring): the POV lead's face is the most-seen face unless its lift there is negative. A face on screen almost all the time has a base rate near 1, so its lift is near 0 for everyone: this is the one place screen time counts.
        string? povLead = null;
        if (inp.Pov is { Length: > 0 } pv0 && PovGender(pv0) is { } povG)
            povLead = chars.FirstOrDefault(c => RoleLabels.IsLead(c.Role) && c.Gender == povG && c.Moments.Count > 0)?.Id;
        if (povLead != null && res.MostSeen is { } ms && ById(povLead) is { } pl && alive[povLead].Contains(ms) && Lift(pl, ms) >= -0.02)
        {
            pairs.RemoveAll(p => p.C == pl && p.Face == ms);
            pairs.Add((pl, ms, 1 + Score(pl, ms), CandIdx(povLead, ms), Hits(pl, ms)));
            picks[povLead].Note = $"pov prior: face {ms} is the most-seen face and lift there is {Lift(pl, ms):0.00} (not negative)";
        }
        // scores within TieBand of a character's top are ties: the model's listed order (the stored tie) decides among them
        foreach (var g in pairs.GroupBy(p => p.C).ToList())
        {
            double top = g.Max(p => p.Lift);
            for (int i = 0; i < pairs.Count; i++) if (pairs[i].C == g.Key && pairs[i].Idx < 99 && pairs[i].Lift >= top - st.TieBand && pairs[i].Lift < top) pairs[i] = pairs[i] with { Lift = top };
        }
        Ch? ById(string id) => chars.FirstOrDefault(c => c.Id == id);
        var best = chars.Select(c => (C: c, P: pairs.Where(p => p.C == c).OrderByDescending(p => p.Lift).ThenBy(p => p.Idx).ThenBy(p => p.Face).Cast<(Ch C, int Face, double Lift, int Idx, int Hits)?>().FirstOrDefault())).Where(x => x.P != null).ToList();

        // 4. alias: characters whose best face is the same cluster
        var fixedFace = new Dictionary<string, int>(); var dropped = new HashSet<string>(); var rejected = new HashSet<string>(); var lostFace = new HashSet<(string, int)>();
        var groups = best.GroupBy(x => x.P!.Value.Face).ToDictionary(g => g.Key, g => g.Select(x => (C: x.C, Lift: x.P!.Value.Lift)).ToList());
        // a face that only the clock excluded for a character (its first story time is later: the face was on screen under another name) joins the group of the face's best character, to be confirmed as an alias or not
        // a face the model tied to a character (a candidate) that is another character's best face: the two may be one person (Lai Shun tied to the face that is Zhao Yunzhou's)
        foreach (var c in chars)
            foreach (var cd in picks[c.Id].Candidates)
                if (groups.TryGetValue(cd.Face, out var gl2) && !gl2.Any(x => x.C == c) && !Conflict(gl2[0].C, c, st, inp.Claims) && alive[c.Id].Contains(cd.Face) && Lift(c, cd.Face) >= -0.02)
                    gl2.Add((c, Score(c, cd.Face)));
        foreach (var g in groups.Where(g => g.Value.Count > 1))
        {
            var ordered = g.Value.OrderByDescending(x => Billing(x.C)).ThenByDescending(x => IsStored(x.C.Id, g.Key) ? 1 : 0).ThenByDescending(x => x.Lift).ThenByDescending(x => x.C.Moments.Count).ThenBy(x => x.C.Id, StringComparer.Ordinal).Select(x => x.C).ToList();
            var anchor = ordered[0];
            foreach (var other in ordered.Skip(1))
            {
                if (dropped.Contains(anchor.Id) || dropped.Contains(other.Id) || fixedFace.ContainsKey(other.Id) || Conflict(anchor, other, st, inp.Claims)) continue;
                var (keep, drop) = anchor.Moments.Count >= other.Moments.Count ? (anchor, other) : (other, anchor);
                if (fixedFace.TryGetValue(keep.Id, out var kf) && kf != g.Key) continue;   // already merged onto another face
                var q = new AliasQuestion(keep.Id, keep.Name, drop.Id, drop.Name, g.Key, LookLine(inp, g.Key), ClaimsOf(keep, inp), ClaimsOf(drop, inp))
                {
                    Plot = inp.Plot, KeepWho = S(keep.Node["who"]), DropWho = S(drop.Node["who"]),
                    Evidence = $"it is on screen during {Hits(keep, g.Key)} of {keep.Moments.Count} of {keep.Name}'s moments and {Hits(drop, g.Key)} of {drop.Moments.Count} of {drop.Name}'s (the drama-wide rate is {res.Base[g.Key]:0.00})",
                };
                bool? ans = inp.Confirm?.Invoke(q);
                res.AliasQuestions.Add(new JsonObject { ["keep"] = keep.Id, ["drop"] = drop.Id, ["keepName"] = keep.Name, ["dropName"] = drop.Name, ["face"] = g.Key, ["answer"] = ans == null ? "not asked" : ans == true ? "yes" : "no", ["why"] = q.Why });
                if (ans == true)
                {
                    res.Merges.Add(new Merge(keep.Id, drop.Id, g.Key, keep.Name, drop.Name)); dropped.Add(drop.Id); fixedFace[keep.Id] = g.Key;
                    picks[drop.Id].Status = "merged"; picks[drop.Id].Note = $"same person as {keep.Id} {keep.Name} (face {g.Key})";
                    if (drop == anchor) anchor = keep;
                }
                else if (ans == false)
                {
                    bool Has(Ch x) => pairs.Any(p => p.C == x && p.Face == g.Key);
                    var loser = !Has(anchor) ? anchor : !Has(other) ? other : other;
                    var winner = loser == anchor ? other : anchor;
                    // a character the clock had already excluded from this face is simply denied it; one whose best face this was is left unpaired
                    if (best.Any(x => x.C == loser && x.P!.Value.Face == g.Key))
                    {
                        rejected.Add(loser.Id); lostFace.Add((loser.Id, g.Key));
                        if (IsLead(winner) && !fixedFace.ContainsKey(winner.Id) && Lift(winner, g.Key) >= st.LeadLift) fixedFace[winner.Id] = g.Key;
                        picks[loser.Id].Note = $"best face {g.Key} is also {winner.Id} {winner.Name}'s; the model says they are different people: left unpaired";
                        res.Problems.Add(DescribeProblems.Row("check:pairing", "faces", "cast.face", $"{loser.Id} {loser.Name} and {winner.Id} {winner.Name} both fit face {g.Key} best; not the same person, face given to {winner.Id}; {loser.Id} left unpaired", loser.Id, ["cast.face", "cast.same"]));
                    }
                }
            }
        }

        // 2a. v2: stored faces are kept unless a hard rule removes them (mixed cluster; held by another with a stronger claim: lift gap, or a different roster gender with lift evidence).
        // Looks gender/age against the roster is a soft signal (a problem row; the face moves only for a different face with lift >= SoftLift). Leads move only for a different face with lift >= LeadLift.
        var best2 = best.ToDictionary(x => x.C.Id, x => x.P!.Value.Face);
        (Ch? O, string? Why) Holder(Ch c, int f)
        {
            double mine = c.Moments.Count == 0 ? 0 : Lift(c, f);
            foreach (var o in chars)
            {
                if (o == c || dropped.Contains(o.Id) || o.Moments.Count < (IsStored(o.Id, f) ? 1 : st.AddressMin) || !best2.TryGetValue(o.Id, out var ob) || ob != f || Hits(o, f) < st.MinHits) continue;
                double ol = Lift(o, f);
                // v3: billing order lead > main > supporting > minor. A lead keeps a stored face against any lift rule; a lower-billed character never takes a face from a higher-billed one on lift alone.
                if (IsStored(c.Id, f) && (IsLead(c) || Billing(o) < Billing(c))) continue;
                if (ol - mine >= st.HoldGap) return (o, $"held by {o.Id} {o.Name} with stronger evidence (lift {ol:0.00} against {mine:0.00}, gap at least {st.HoldGap:0.0})");
                if (c.Gender != null && o.Gender != null && c.Gender != o.Gender && ol >= st.MinLift && ol > mine) return (o, $"face belongs to {o.Id} {o.Name}, a character of a different roster gender, with lift evidence ({ol:0.00} against {mine:0.00})");
            }
            return (null, null);
        }
        static int Billing(Ch c) => RoleLabels.IsLead(c.Role) || RoleLabels.IsSecond(c.Role) ? 3 : c.Role switch { "main" => 2, "supporting" => 1, _ => 0 };
      /// <summary>The gender ("f"/"m") of a drama's POV ("female"/"male"), else null.</summary>
      static string? PovGender(string pov) => pov.StartsWith("female", StringComparison.OrdinalIgnoreCase) ? "f" : pov.StartsWith("male", StringComparison.OrdinalIgnoreCase) ? "m" : null;
        static bool IsLead(Ch c) => RoleLabels.IsLead(c.Role) || RoleLabels.IsSecond(c.Role);
        void Row(Ch c, string what) => res.Problems.Add(DescribeProblems.Row("check:pairing", "faces", "cast.face", what, c.Id, ["cast.face", "cast.same"]));
        var pinned = new List<(Ch C, int Face, double Lift)>();
        foreach (var c in chars)
        {
            if (dropped.Contains(c.Id) || fixedFace.ContainsKey(c.Id)) continue;
            var stored = (inp.Current.GetValueOrDefault(c.Id) ?? []).Where(samples.ContainsKey).Where(f => !lostFace.Contains((c.Id, f))).Distinct().ToList();
            if (stored.Count == 0) continue;
            var p = picks[c.Id]; int? sf = null;
            foreach (var f in stored)
            {
                var hard = inp.Mixed.Contains(f) ? "cluster is mixed (more than one person)" : Holder(c, f).Why;
                if (hard == null) { sf = f; break; }
                p.Excluded.Add(new Exclusion(f, hard));
            }
            if (sf == null) { Row(c, $"{c.Id} {c.Name}: the stored face is excluded by a hard rule ({p.Excluded.Last().Reason}); paired by evidence instead"); continue; }
            double sl = c.Moments.Count == 0 ? 0 : Lift(c, sf.Value); int use = sf.Value; string? note = null;
            // the best different face by evidence that nobody stronger holds
            int? nf = null; double nl = 0;
            foreach (var f in alive[c.Id]) if (f != use && c.Moments.Count > 0 && Hits(c, f) >= st.MinHits && Lift(c, f) > nl && Holder(c, f).O == null) { nf = f; nl = Lift(c, f); }
            bool lead = IsLead(c); bool softHit = soft.TryGetValue((c.Id, use), out var softWhy);
            if (nf != null && nl > sl && !lead && softHit && nl >= st.SoftLift)
            {
                note = $"changed from stored face {use} (lift {sl:0.00}) to face {nf} (lift {nl:0.00}); {softWhy}";
                Row(c, $"{c.Id} {c.Name}: {note}");
                p.Excluded.Add(new Exclusion(use, "replaced by a face with stronger evidence")); use = nf.Value; sl = nl;
            }
            else
            {
                if (softHit) Row(c, $"{c.Id} {c.Name}: stored face {use} {softWhy}; kept (roster gender and looks can both be wrong; no other face has lift >= {st.SoftLift:0.00}{(nf != null ? $", best other f{nf} {nl:0.00}" : "")})");
                if (lead && nf != null && nl >= st.MinLift) Row(c, $"{c.Id} {c.Name} ({c.Role}): keeps stored face {use} (lift {sl:0.00}); face {nf} has lift {nl:0.00}, below {st.LeadLift:0.00}, not enough to move a lead");
                if (timeNote.TryGetValue((c.Id, use), out var tn)) Row(c, $"{c.Id} {c.Name}: stored face {use} kept; {tn}");
                note = "stored face kept";
            }
            p.Note = note; p.Kept = true; pinned.Add((c, use, sl));
        }
        // 2b. one face per character, strongest first (pinned stored faces first)
        var holder = new Dictionary<int, string>(); var chosen = new Dictionary<string, (int Face, double Lift)>();
        foreach (var kv in fixedFace) { holder[kv.Value] = kv.Key; var k = ById(kv.Key)!; chosen[kv.Key] = (kv.Value, Score(k, kv.Value)); }
        foreach (var pn in pinned.OrderByDescending(x => Billing(x.C)).ThenByDescending(x => x.Lift).ThenBy(x => x.C.Id, StringComparer.Ordinal))
        {
            if (holder.TryGetValue(pn.Face, out var hh)) { picks[pn.C.Id].Excluded.Add(new Exclusion(pn.Face, $"held by {hh} {ById(hh)!.Name} with stronger evidence (lift {chosen[hh].Lift:0.00} against {pn.Lift:0.00})")); picks[pn.C.Id].Kept = false; continue; }
            holder[pn.Face] = pn.C.Id; chosen[pn.C.Id] = (pn.Face, pn.Lift);
        }
        foreach (var p in pairs.OrderByDescending(p => p.Lift).ThenBy(p => p.Idx).ThenByDescending(p => p.Hits).ThenBy(p => p.Face).ThenBy(p => p.C.Id, StringComparer.Ordinal))
        {
            if (chosen.ContainsKey(p.C.Id) || dropped.Contains(p.C.Id) || lostFace.Contains((p.C.Id, p.Face))) continue;
            if (holder.TryGetValue(p.Face, out var h))
            {
                var hp = chosen[h];
                picks[p.C.Id].Excluded.Add(new Exclusion(p.Face, $"held by {h} {ById(h)!.Name} with stronger evidence (lift {hp.Lift:0.00} against {p.Lift:0.00})"));
                if (Billing(ById(h)!) > Billing(p.C) && p.Lift > hp.Lift && inp.Current.GetValueOrDefault(h)?.Contains(p.Face) == true)
                    Row(p.C, $"{p.C.Id} {p.C.Name} ({(p.C.Role.Length > 0 ? p.C.Role : "no role")}) fits face {p.Face} better (lift {p.Lift:0.00}) than {h} {ById(h)!.Name} ({ById(h)!.Role}, lift {hp.Lift:0.00}); kept with {h} by billing; {p.C.Id} left unpaired");
                continue;
            }
            holder[p.Face] = p.C.Id; chosen[p.C.Id] = (p.Face, p.Lift);
        }
        foreach (var (id, (f, lift)) in chosen)
        {
            var pk = picks[id]; pk.Face = f; pk.Lift = lift; pk.Status = "paired";
            if (!pk.Kept && pk.Excluded.Count > 0 && (inp.Current.GetValueOrDefault(id)?.Any(s => pk.Excluded.Any(e => e.Face == s)) ?? false))
                pk.Note ??= $"stored face excluded ({pk.Excluded.First(e => inp.Current[id].Contains(e.Face)).Reason}); face {f} by elimination and evidence (lift {lift:0.00})";
        }
        foreach (var c in chars) { picks[c.Id].Face ??= null; res.Picks[c.Id] = picks[c.Id]; }

        // 2b. owner, 2026-12-20: the POV lead whose face is not the most-seen face, while the most-seen face is another character's stored face and the lead is on screen with it far more than with her own:
        // ask whether they are two people with one face (a face-swap or disguise). Yes: both hold the face, the lead's primary face is the most-seen one, her own face stays a secondary face when it is from the opening.
        if (inp.Pov is { Length: > 0 } pov0 && inp.Confirm != null && res.MostSeen is { } ms0)
        {
            var g0 = PovGender(pov0);
            var ld = g0 == null ? null : chars.FirstOrDefault(c => RoleLabels.IsLead(c.Role) && c.Gender == g0);
            if (ld != null && picks[ld.Id] is { Status: "paired", Face: { } own } lp && own != ms0 && Hits(ld, ms0) > Hits(ld, own) && Hits(ld, ms0) >= st.MinHits)
            {
                var other0 = chars.FirstOrDefault(o => o != ld && picks[o.Id].Status == "paired" && picks[o.Id].Face == ms0 && IsStored(o.Id, ms0));
                if (other0 != null)
                {
                    var q0 = new AliasQuestion(ld.Id, ld.Name, other0.Id, other0.Name, ms0, LookLine(inp, ms0), ClaimsOf(ld, inp), ClaimsOf(other0, inp))
                    {
                        Plot = inp.Plot, KeepWho = S(ld.Node["who"]), DropWho = S(other0.Node["who"]),
                        Evidence = $"it is the most-seen face of the drama and is on screen during {Hits(ld, ms0)} of {ld.Moments.Count} of {ld.Name}'s moments (her own marked face {own}: {Hits(ld, own)}) and {Hits(other0, ms0)} of {other0.Moments.Count} of {other0.Name}'s",
                    };
                    bool? a0 = inp.Confirm(q0);
                    res.AliasQuestions.Add(new JsonObject { ["keep"] = ld.Id, ["drop"] = other0.Id, ["keepName"] = ld.Name, ["dropName"] = other0.Name, ["face"] = ms0, ["answer"] = a0 == null ? "not asked" : a0 == true ? "yes" : q0.Shared ? "same face, different people" : "no", ["why"] = q0.Why });
                    if (a0 == false && q0.Shared)
                    {
                        bool opening = samples.TryGetValue(own, out var os) && os.Count > 0 && os.Min() < 600;
                        lp.Also.Clear(); if (opening) lp.Also.Add(own);
                        lp.Face = ms0; lp.Lift = Lift(ld, ms0); lp.Shared = true; picks[other0.Id].Shared = true;
                        lp.Note = $"face {ms0} shared with {other0.Id} {other0.Name} (same face, different people: {q0.Why}); primary by the POV prior (most-seen face); " + (opening ? $"own face {own} kept as a secondary face (first seen at {os!.Min():0} s)" : $"marked face {own} dropped (not from the opening)");
                        picks[other0.Id].Note = $"keeps face {ms0}, which {ld.Id} {ld.Name} shares";
                    }
                }
            }
        }

        // 2c. owner, 2026-12-20: twins and look-alikes. A main-or-higher character left without a face whose best face is one a main-or-higher character holds: ask the same question.
        // Shared (a quoted reason): both hold the face.
        if (inp.Confirm != null)
            foreach (var c in chars.Where(c => Billing(c) >= 2 && picks[c.Id].Status != "paired" && !picks[c.Id].Shared))
            {
                var tw = pairs.Where(p => p.C == c && p.Lift >= st.MinLift).OrderByDescending(p => p.Lift).Select(p => ((int Face, double Lift)?)(p.Face, p.Lift)).FirstOrDefault();
                if (tw == null || !holder.TryGetValue(tw.Value.Face, out var hid) || hid == c.Id || ById(hid) is not { } hc || Billing(hc) < 2 || picks[hid].Face != tw.Value.Face) continue;
                var q1 = new AliasQuestion(hc.Id, hc.Name, c.Id, c.Name, tw.Value.Face, LookLine(inp, tw.Value.Face), ClaimsOf(hc, inp), ClaimsOf(c, inp))
                {
                    Plot = inp.Plot, KeepWho = S(hc.Node["who"]), DropWho = S(c.Node["who"]),
                    Evidence = $"face {tw.Value.Face} is {c.Name}'s best face (lift {tw.Value.Lift:0.00}) and {hc.Name}'s pick",
                };
                bool? a1 = inp.Confirm(q1);
                res.AliasQuestions.Add(new JsonObject { ["keep"] = hc.Id, ["drop"] = c.Id, ["keepName"] = hc.Name, ["dropName"] = c.Name, ["face"] = tw.Value.Face, ["answer"] = a1 == null ? "not asked" : a1 == true ? "yes" : q1.Shared ? "same face, different people" : "no", ["why"] = q1.Why });
                if (a1 == false && q1.Shared)
                {
                    var pk = picks[c.Id]; pk.Face = tw.Value.Face; pk.Lift = tw.Value.Lift; pk.Status = "paired"; pk.Shared = true; picks[hid].Shared = true;
                    pk.Note = $"face {tw.Value.Face} shared with {hid} {hc.Name} (same face, different people: {q1.Why})";
                }
            }

        // 3. soft prior: the POV lead should hold the most-seen face
        if (inp.Pov is { Length: > 0 } pov)
        {
            var povG1 = PovGender(pov);
            var lead = povG1 == null ? null : chars.FirstOrDefault(c => RoleLabels.IsLead(c.Role) && c.Gender == povG1);
            if (lead != null && picks[lead.Id] is { Face: { } lf, Lift: { } ll } && lf != res.MostSeen && ll >= 0)
                res.Problems.Add(DescribeProblems.Row("check:pov", "faces", "cast.face",
                    $"pov lead is not the most-seen face: {pov} drama, lead {lead.Id} {lead.Name} has face {lf} ({samples[lf].Count} samples), the most-seen face is {res.MostSeen} ({samples[res.MostSeen!.Value].Count} samples)", lead.Id, ["cast.face", "cast.same"]));
        }
        return res;
    }

    /// <summary>The evidence moments of a character: the roster's times plus the (1 to 3) times of each claim that names it. No fill-in between a claim's first and last time (a 30-minute claim is not 60 moments).</summary>
    public static List<string> NamesOf(JsonObject c)
    {
        var names = new List<string> { S(c["en"]) };
        foreach (var a in c["aliases"] as JsonArray ?? []) names.Add(a is JsonObject ao ? S(ao["en"]) : S(a));
        foreach (var a in c["alt"] as JsonArray ?? []) names.Add(S(a));
        return names.Where(n => n.Length >= 3).Distinct().ToList();
    }

    public static List<int> RawMoments(JsonObject c, JsonArray claims)
    {
        var names = NamesOf(c);
        var ts = new List<int>();
        foreach (var x in c["times"] as JsonArray ?? []) if (Secs(S(x)) is { } s0) ts.Add(s0);
        foreach (var cl in claims.OfType<JsonObject>())
            if (names.Any(n => S(cl["claim"]).Contains(n, StringComparison.Ordinal)))
                foreach (var x in cl["times"] as JsonArray ?? []) if (Secs(S(x)) is { } s1) ts.Add(s1);
        return ts.Distinct().OrderBy(x => x).ToList();
    }

    static int? Secs(string t) { if (t.Length == 0) return null; var p = t.Trim('[', ']').Split(':'); var n = new List<int>(); foreach (var q in p) { if (!int.TryParse(q, out var i)) return null; n.Add(i); } return n.Count == 3 ? n[0] * 3600 + n[1] * 60 + n[2] : n.Count == 2 ? n[0] * 60 + n[1] : n.Count == 1 ? n[0] : null; }

    static bool Conflict(Ch a, Ch b, Settings st, JsonArray claims) => ConflictBySpan(a, b, st);

    static bool ConflictBySpan(Ch a, Ch b, Settings st)
    {
        if (a.Moments.Count < st.TimeMinMoments * 2 || b.Moments.Count < st.TimeMinMoments * 2) return false;   // a character with a few moments (a disguise name) cannot conflict by span; the model's answer decides
        double lo = Math.Max(a.Moments[0], b.Moments[0]), hi = Math.Min(a.Moments[^1], b.Moments[^1]);
        double shorter = Math.Min(a.Moments[^1] - a.Moments[0], b.Moments[^1] - b.Moments[0]);
        return hi > lo && (shorter <= 0 || (hi - lo) / shorter > st.SpanConflict);
    }

    static string LookLine(Input inp, int f) => inp.Looks.TryGetValue(f, out var l) ? $"{S(l["gender"])} {S(l["age"])} {S(l["phrase"])}".Trim() : "unknown";

    static List<string> ClaimsOf(Ch c, Input inp)
    {
        var names = new List<string> { S(c.Node["en"]) };
        foreach (var a in c.Node["aliases"] as JsonArray ?? []) names.Add(a is JsonObject ao ? S(ao["en"]) : S(a));
        foreach (var a in c.Node["alt"] as JsonArray ?? []) names.Add(S(a));
        names = names.Where(n => n.Length >= 3).Distinct().ToList();
        return inp.Claims.OfType<JsonObject>().Where(cl => names.Any(n => S(cl["claim"]).Contains(n, StringComparison.Ordinal)))
            .Select(cl => $"[{string.Join(", ", (cl["times"] as JsonArray ?? []).Select(S))}] {S(cl["claim"])}").Take(8).ToList();
    }
}
