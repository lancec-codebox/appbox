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
    public const string Version = "pairer v1";

    public sealed record Settings(int Window = 120, double TimeTolerance = 180, double TimeShare = 0.10, double AddressRatio = 3, int AddressMin = 8,
        double TieBand = 0.03, double MinLift = 0.10, int MinHits = 3, double AgeGap = 25, double SpanConflict = 0.6, int Grid = 30, int TimeMinMoments = 5, double ShrinkK = 6);

    public sealed record Candidate(int Face, string? Why = null);
    public sealed record AliasQuestion(string KeepId, string KeepName, string DropId, string DropName, int Face, string Looks, IReadOnlyList<string> KeepClaims, IReadOnlyList<string> DropClaims);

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
        public Dictionary<int, string> Owner => Picks.Values.Where(p => p.Face != null && p.Status == "paired").ToDictionary(p => p.Face!.Value, p => p.C);

        public JsonObject ToJson(Input inp)
        {
            var ch = new JsonArray();
            foreach (var p in Picks.Values)
                ch.Add(new JsonObject
                {
                    ["c"] = p.C, ["name"] = p.Name, ["face"] = p.Face, ["lift"] = p.Lift == null ? null : Math.Round(p.Lift.Value, 3), ["status"] = p.Status, ["moments"] = p.Moments, ["note"] = p.Note,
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
        if (role is "female lead" or "second female lead") return "f";   // a lead's role says the gender; the who-text may be about someone else
        if (role is "male lead" or "second male lead") return "m";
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
        var ids = roles.Keys.Concat(inp.Candidates.Keys).Where(roster.ContainsKey).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        var chars = ids.Select(id => new Ch { Id = id, Node = roster[id], Role = roles.GetValueOrDefault(id) ?? "", Moments = RawMoments(roster[id], inp.Claims), Name = S(roster[id]["en"]) }).ToList();
        foreach (var c in chars) { c.Gender = RosterGender(c.Node, c.Role); c.Age = RosterAge(c.Node); c.Names = NamesOf(c.Node); }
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
        foreach (var c in chars)
        {
            var ok = new List<int>(); var p = picks[c.Id];
            foreach (var f in faces)
            {
                string? why = null; bool timeOnly = false; var look = inp.Looks.GetValueOrDefault(f); var s = samples[f];
                if (inp.Mixed.Contains(f)) why = "cluster is mixed (more than one person)";
                else if (c.Gender != null && LooksGender(look) is { } lg && lg != c.Gender) why = $"looks {S(look?["gender"])} but roster says {(c.Gender == "f" ? "female" : "male")}";
                else if (c.Age is { } ra && LooksAge(look) is { } la && Math.Abs(ra - la) >= st.AgeGap) why = $"looks {S(look?["age"])} but roster says about {ra:0}";
                else if (c.Moments.Count >= st.TimeMinMoments)
                {
                    double first = c.Moments[0], last = c.Moments[^1];
                    int before = s.Count(t => t < first - st.TimeTolerance), after = s.Count(t => t > last + st.TimeTolerance);
                    if (before >= st.TimeShare * s.Count && before > 0) { why = $"on screen {before} of {s.Count} samples before the character's first story time {Clock(first)} (tolerance {st.TimeTolerance:0} s)"; timeOnly = true; }
                    else if (after >= st.TimeShare * s.Count && after > 0) { why = $"on screen {after} of {s.Count} samples after the character's last story time {Clock(last)} (tolerance {st.TimeTolerance:0} s)"; timeOnly = true; }
                }
                if (why == null && c.Moments.Count > 0)   // a character with no evidence moments of its own has nothing to compare with
                {
                    var mine = Share(c, f);
                    foreach (var o in chars)
                    {
                        if (o.Id == c.Id) continue;
                        int oh = Hits(o, f);
                        if (oh >= st.AddressMin && Share(o, f) >= st.AddressRatio * Math.Max(mine, 1e-9)) { why = $"on screen during {o.Id} {o.Name}'s moments ({oh} of {o.Moments.Count}, share {Share(o, f):0.00}) far more than during this character's ({Hits(c, f)} of {c.Moments.Count}, share {mine:0.00})"; break; }
                    }
                }
                if (why != null) { p.Excluded.Add(new Exclusion(f, why)); if (timeOnly) (lateOnly.TryGetValue(c.Id, out var lo2) ? lo2 : lateOnly[c.Id] = []).Add(f); } else ok.Add(f);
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
        if (inp.Pov is { Length: > 0 } pv0 && (pv0.StartsWith("female", StringComparison.OrdinalIgnoreCase) ? "female lead" : pv0.StartsWith("male", StringComparison.OrdinalIgnoreCase) ? "male lead" : null) is { } povRole)
            povLead = chars.FirstOrDefault(c => c.Role == povRole && c.Moments.Count > 0)?.Id;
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
        var fixedFace = new Dictionary<string, int>(); var dropped = new HashSet<string>(); var rejected = new HashSet<string>();
        var groups = best.GroupBy(x => x.P!.Value.Face).ToDictionary(g => g.Key, g => g.Select(x => (C: x.C, Lift: x.P!.Value.Lift)).ToList());
        // a face that only the clock excluded for a character (its first story time is later: the face was on screen under another name) joins the group of the face's best character, to be confirmed as an alias or not
        foreach (var c in chars)
            foreach (var f in lateOnly.GetValueOrDefault(c.Id) ?? [])
                if (groups.TryGetValue(f, out var gl) && !gl.Any(x => x.C == c) && !Conflict(gl[0].C, c, st, inp.Claims) && Lift(c, f) >= st.MinLift && Hits(c, f) >= st.MinHits) gl.Add((c, Score(c, f)));
        // a face the model tied to a character (a candidate) that is another character's best face: the two may be one person (Lai Shun tied to the face that is Zhao Yunzhou's)
        foreach (var c in chars)
            foreach (var cd in picks[c.Id].Candidates)
                if (groups.TryGetValue(cd.Face, out var gl2) && !gl2.Any(x => x.C == c) && !Conflict(gl2[0].C, c, st, inp.Claims) && (alive[c.Id].Contains(cd.Face) || lateOnly.GetValueOrDefault(c.Id)?.Contains(cd.Face) == true) && Lift(c, cd.Face) >= -0.02)
                    gl2.Add((c, Score(c, cd.Face)));
        foreach (var g in groups.Where(g => g.Value.Count > 1))
        {
            var ordered = g.Value.OrderByDescending(x => x.Lift).ThenByDescending(x => x.C.Moments.Count).ThenBy(x => x.C.Id, StringComparer.Ordinal).Select(x => x.C).ToList();
            var anchor = ordered[0];
            foreach (var other in ordered.Skip(1))
            {
                if (dropped.Contains(anchor.Id) || dropped.Contains(other.Id) || fixedFace.ContainsKey(other.Id) || Conflict(anchor, other, st, inp.Claims)) continue;
                var (keep, drop) = anchor.Moments.Count >= other.Moments.Count ? (anchor, other) : (other, anchor);
                if (fixedFace.TryGetValue(keep.Id, out var kf) && kf != g.Key) continue;   // already merged onto another face
                var q = new AliasQuestion(keep.Id, keep.Name, drop.Id, drop.Name, g.Key, LookLine(inp, g.Key), ClaimsOf(keep, inp), ClaimsOf(drop, inp));
                bool? ans = inp.Confirm?.Invoke(q);
                res.AliasQuestions.Add(new JsonObject { ["keep"] = keep.Id, ["drop"] = drop.Id, ["keepName"] = keep.Name, ["dropName"] = drop.Name, ["face"] = g.Key, ["answer"] = ans == null ? "not asked" : ans == true ? "yes" : "no" });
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
                        rejected.Add(loser.Id);
                        picks[loser.Id].Note = $"best face {g.Key} is also {winner.Id} {winner.Name}'s; the model says they are different people: left unpaired";
                        res.Problems.Add(DescribeProblems.Row("check:pairing", "faces", "cast.face", $"{loser.Id} {loser.Name} and {winner.Id} {winner.Name} both fit face {g.Key} best; not the same person, face given to {winner.Id}; {loser.Id} left unpaired", loser.Id, ["cast.face", "cast.same"]));
                    }
                }
            }
        }

        // 2b. one face per character, strongest first
        var holder = new Dictionary<int, string>(); var chosen = new Dictionary<string, (int Face, double Lift)>();
        foreach (var kv in fixedFace) { holder[kv.Value] = kv.Key; var k = ById(kv.Key)!; chosen[kv.Key] = (kv.Value, Score(k, kv.Value)); }
        foreach (var p in pairs.OrderByDescending(p => p.Lift).ThenBy(p => p.Idx).ThenByDescending(p => p.Hits).ThenBy(p => p.Face).ThenBy(p => p.C.Id, StringComparer.Ordinal))
        {
            if (chosen.ContainsKey(p.C.Id) || dropped.Contains(p.C.Id) || rejected.Contains(p.C.Id)) continue;
            if (holder.TryGetValue(p.Face, out var h))
            {
                var hp = chosen[h];
                picks[p.C.Id].Excluded.Add(new Exclusion(p.Face, $"held by {h} {ById(h)!.Name} with stronger evidence (lift {hp.Lift:0.00} against {p.Lift:0.00})"));
                continue;
            }
            holder[p.Face] = p.C.Id; chosen[p.C.Id] = (p.Face, p.Lift);
        }
        foreach (var (id, (f, lift)) in chosen) { var pk = picks[id]; pk.Face = f; pk.Lift = lift; pk.Status = "paired"; }
        foreach (var c in chars) { picks[c.Id].Face ??= null; res.Picks[c.Id] = picks[c.Id]; }

        // 3. soft prior: the POV lead should hold the most-seen face
        if (inp.Pov is { Length: > 0 } pov)
        {
            var role = pov.StartsWith("female", StringComparison.OrdinalIgnoreCase) ? "female lead" : pov.StartsWith("male", StringComparison.OrdinalIgnoreCase) ? "male lead" : null;
            var lead = role == null ? null : chars.FirstOrDefault(c => c.Role == role);
            if (lead != null && picks[lead.Id] is { Face: { } lf, Lift: { } ll } && lf != res.MostSeen && ll >= 0)
                res.Problems.Add(DescribeProblems.Row("check:pov", "faces", "cast.face",
                    $"pov lead is not the most-seen face: {pov} drama, {role} {lead.Id} {lead.Name} has face {lf} ({samples[lf].Count} samples), the most-seen face is {res.MostSeen} ({samples[res.MostSeen!.Value].Count} samples)", lead.Id, ["cast.face", "cast.same"]));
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
