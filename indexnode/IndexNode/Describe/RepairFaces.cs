using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// `describe repair-faces` core (face pairing v1, 2026-12-19): re-pairs the faces of ONE stored entry from its stored data, no transcript re-read. Pure: the entry's cast (entryCast items: role, who, character {en, zh, alt}, faces),
/// its face rows (entryFaces: face, c, looks, mixed, portrait), the claims, the face samples of the main clusters and the POV tag go in; the new cast faces, the new face rows and a report come out.
/// The stored ties are the only candidates (no model candidates exist for a stored entry); the exclusions and the scoring apply to ALL main faces. A character the pairer finds no evidence for keeps its stored face
/// when no hard exclusion hit it and nobody else took it (a repair never drops a tie without a reason).
/// </summary>
public static class RepairFaces
{
    public const string Mark = "faces re-paired 2026-12 (pairer v1)";
        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static List<int> Faces(JsonNode? n) => (n as JsonArray ?? []).Select(x => x is JsonValue v && v.TryGetValue<int>(out var i) ? (int?)i : null).OfType<int>().ToList();

    public sealed class Outcome
    {
        public required JsonArray Cast { get; init; }
        public required JsonArray FaceRows { get; init; }
        public required FacePairer.Result Pairing { get; init; }
        /// <summary>One entry per cast row whose faces changed (or that merged away): index in the stored cast, id, name, role, before, after, why.</summary>
        public List<JsonObject> Changes { get; } = [];
        public int LeadChanges => Changes.Count(c => RoleLabels.IsLead(S(c["role"])));
        public int Merges => Pairing.Merges.Count;
        public required JsonObject Report { get; init; }
    }

    /// <summary>The ids the pairer uses for the cast rows: the id the face rows give the row's first face (else the row's own c, else n&lt;index&gt;), made unique.</summary>
    public static List<string> CastIds(JsonArray cast, JsonArray faceRows)
    {
        var of = faceRows.OfType<JsonObject>().Where(f => S(f["c"]).Length > 0 && f["face"] is JsonValue).GroupBy(f => (int)f["face"]!).ToDictionary(g => g.Key, g => S(g.First()["c"]));
        var ids = new List<string>(); var used = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        foreach (var c in cast.OfType<JsonObject>())
        {
            var id = S(c["c"]);
            if (id.Length == 0) id = Faces(c["faces"]).Select(f => of.GetValueOrDefault(f)).FirstOrDefault(x => !string.IsNullOrEmpty(x)) ?? "";
            if (id.Length == 0 || !used.Add(id)) { id = $"n{i}"; while (!used.Add(id)) id += "_"; }
            ids.Add(id); i++;
        }
        return ids;
    }

    public static Outcome Repair(JsonArray entryCast, JsonArray entryFaces, JsonArray claims, IReadOnlyDictionary<int, List<double>> allSamples, string? pov, Func<FacePairer.AliasQuestion, bool?>? confirm, FacePairer.Settings? settings = null, string plot = "")
    {
        var ids = CastIds(entryCast, entryFaces);
        var rows = entryFaces.OfType<JsonObject>().Where(f => f["face"] is JsonValue).ToList();
        var main = rows.Select(r => (int)r["face"]!).ToHashSet();
        var samples = allSamples.Where(k => main.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value);
        var roster = new JsonArray(); var cast = new JsonArray();
        var cands = new Dictionary<string, List<FacePairer.Candidate>>(); var current = new Dictionary<string, List<int>>();
        var items = entryCast.OfType<JsonObject>().ToList();
        for (int i = 0; i < items.Count; i++)
        {
            var c = items[i]; var ch = c["character"] as JsonObject; var id = ids[i];
            roster.Add(new JsonObject { ["id"] = id, ["en"] = S(ch?["en"]), ["zh"] = S(ch?["zh"]), ["alt"] = (ch?["alt"] as JsonArray ?? []).DeepClone(), ["who"] = S(c["who"]), ["gender"] = RoleLabels.Hint(c["gender"]), ["times"] = new JsonArray() });
            cast.Add(new JsonObject { ["c"] = id, ["role"] = S(c["role"]), ["gender"] = RoleLabels.Hint(c["gender"]) });
            var f = Faces(c["faces"]); current[id] = f; cands[id] = f.Select(x => new FacePairer.Candidate(x, "stored tie")).ToList();
        }
        var looks = rows.Where(r => r["looks"] is JsonObject).ToDictionary(r => (int)r["face"]!, r => (JsonObject)r["looks"]!);
        var mixed = rows.Where(r => r["mixed"] is JsonValue v && v.TryGetValue<bool>(out var b) && b).Select(r => (int)r["face"]!).ToHashSet();
        var input = new FacePairer.Input { Roster = roster, Claims = claims, Cast = cast, Samples = samples, Looks = looks, Mixed = mixed, Candidates = cands, Pov = pov, Plot = plot, Current = current, Confirm = confirm, Settings = settings ?? new() };
        var res = FacePairer.Pair(input);

        var owner = res.Owner;   // face -> id
        var newCast = new JsonArray(); var byId = new Dictionary<string, JsonObject>(); var outcomeChanges = new List<JsonObject>();
        var gone = res.Merges.ToDictionary(m => m.Drop, m => m.Keep);
        var after = new Dictionary<string, List<int>>();
        for (int i = 0; i < items.Count; i++)
        {
            var id = ids[i]; var p = res.Picks.GetValueOrDefault(id); List<int> now;
            if (p == null) now = current[id];
            else if (p.Status == "merged") now = [];
            else if (p.Face != null) now = [p.Face.Value, .. p.Also.Where(x => x != p.Face.Value)];   // the primary face first; a shared-face lead keeps her own opening face second
            else
            {   // no evidence found: the stored tie stays when nothing excludes it and nobody else took it
                now = current[id].Where(f => owner.GetValueOrDefault(f) == null && !p.Excluded.Any(e => e.Face == f) && !res.Merges.Any(m => m.Face == f)).Take(1).ToList();
                if (now.Count == 0) now = [];
            }
            after[id] = now;
        }
        for (int i = 0; i < items.Count; i++)
        {
            var c = (JsonObject)items[i].DeepClone(); var id = ids[i];
            if (gone.ContainsKey(id)) continue;   // merged into another row below
            c["faces"] = new JsonArray(after[id].Select(f => (JsonNode?)f).ToArray());
            c["cluster"] = after[id].Count > 0 ? after[id][0] : null;
            newCast.Add(c); byId[id] = c;
        }
        foreach (var m in res.Merges)
        {   // the dropped name becomes an alias of the kept row; the higher role and the villain flag stay with the kept row
            var k = byId[m.Keep];
            var d = items[ids.IndexOf(m.Drop)];
            var alt = k["character"]!["alt"] as JsonArray ?? (JsonArray)(k["character"]!["alt"] = new JsonArray());
            var dn = S(d["character"]?["en"]); if (dn.Length > 0 && !alt.Any(a => S(a) == dn)) alt.Add(dn);
            foreach (var a in d["character"]?["alt"] as JsonArray ?? []) if (S(a).Length > 0 && !alt.Any(x => S(x) == S(a))) alt.Add(S(a));
            if (Cast.Roles.ToList().IndexOf(S(d["role"])) is var rd and >= 0 && (Cast.Roles.ToList().IndexOf(S(k["role"])) is var rk && (rk < 0 || rd < rk))) k["role"] = S(d["role"]);
            if (d["villain"] is JsonValue dv && dv.TryGetValue<bool>(out var vb) && vb) k["villain"] = true;
        }
        // changes
        for (int i = 0; i < items.Count; i++)
        {
            var id = ids[i]; var before = current[id]; var now = after[id]; bool merged = gone.ContainsKey(id);
            if (!merged && before.SequenceEqual(now)) continue;
            var p = res.Picks.GetValueOrDefault(id);
            var why = merged ? $"same person as {gone[id]}: {p?.Note}" : p?.Face != null ? (p.Note != null && p.Kept ? p.Note : $"best evidence: face {p.Face} lift {p.Lift:0.00}") + (p.Note != null && !p.Kept ? "; " + p.Note : "") + (p.Excluded.Count > 0 ? $"; excluded {string.Join(", ", p.Excluded.Select(e => "f" + e.Face + " (" + e.Reason + ")"))}" : "")
                : p != null && p.Excluded.Any(e => before.Contains(e.Face)) ? "stored face excluded: " + p.Excluded.First(e => before.Contains(e.Face)).Reason : p?.Note ?? "no face fits";
            outcomeChanges.Add(new JsonObject { ["index"] = i, ["c"] = id, ["name"] = S(items[i]["character"]?["en"]), ["role"] = S(items[i]["role"]), ["before"] = new JsonArray(before.Select(f => (JsonNode?)f).ToArray()), ["after"] = new JsonArray(now.Select(f => (JsonNode?)f).ToArray()), ["merged"] = merged ? gone[id] : null, ["why"] = why });
        }
        // the face rows follow: each face's c is its new owner; a face nobody holds any more keeps no character
        var holders = new Dictionary<int, string>();
        for (int pass = 0; pass < 2; pass++)   // a face two characters share (the third alias answer) names the one that is not the sharing lead
            for (int i = 0; i < items.Count; i++)
            {
                bool sharing = res.Picks.GetValueOrDefault(ids[i]) is { Shared: true } sp && sp.Note?.StartsWith("keeps face") != true;
                if (gone.ContainsKey(ids[i]) || (pass == 0) == sharing) continue;
                foreach (var f in after[ids[i]]) if (pass == 0) holders[f] = ids[i]; else holders.TryAdd(f, ids[i]);
            }
        var newRows = new JsonArray();
        foreach (var r in entryFaces.OfType<JsonObject>())
        {
            var n = (JsonObject)r.DeepClone();
            if (n["face"] is JsonValue fv && fv.TryGetValue<int>(out var f)) n["c"] = holders.TryGetValue(f, out var h) ? h : null;
            newRows.Add(n);
        }
        var report = new JsonObject
        {
            ["before"] = new JsonArray(items.Select((c, i) => (JsonNode?)new JsonObject { ["c"] = ids[i], ["name"] = S(c["character"]?["en"]), ["role"] = S(c["role"]), ["faces"] = new JsonArray(current[ids[i]].Select(f => (JsonNode?)f).ToArray()) }).ToArray()),
            ["after"] = new JsonArray(items.Select((c, i) => (JsonNode?)new JsonObject { ["c"] = ids[i], ["name"] = S(c["character"]?["en"]), ["role"] = S(c["role"]), ["faces"] = new JsonArray(after[ids[i]].Select(f => (JsonNode?)f).ToArray()), ["merged"] = gone.GetValueOrDefault(ids[i]) }).ToArray()),
            ["changes"] = new JsonArray(outcomeChanges.Select(c => (JsonNode?)c.DeepClone()).ToArray()),
            ["pairing"] = res.ToJson(input),
        };
        var o = new Outcome { Cast = newCast, FaceRows = newRows, Pairing = res, Report = report };
        o.Changes.AddRange(outcomeChanges);
        return o;
    }
}
