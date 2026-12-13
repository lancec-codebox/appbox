using System.Globalization;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.200 (owner 2026-12-12: "in our status in the mobile app, the metrics on describe finishing"): the describe node's own progress record, and the Describe block of the status built from it.
/// One file per node, <c>{prefix}describe/progress/{nodeId}.json</c>, written only by that node (one writer per file), at most once a minute, by the describe stage itself: counts per 10-minute bucket
/// of what it wrote / failed / held / skipped, plus the totals and the candidates left in the node's queue memory. Nothing lists or reads the drama store to make it, and the readers read these small files only.
/// Server time only: every stamp is the node's UTC clock at the moment of the event.
/// </summary>
public sealed class DescribeProgress(string nodeId, string version, int lanes)
{
    public const int KeepMinutes = 25 * 60, BucketMinutes = 10, FlushSeconds = 60;
    public static string Dir(Paths p) => p.Prefix + "describe/progress/";
    public static string File(Paths p, string nodeId) => Dir(p) + nodeId + ".json";

    public const string Written = "written", Failed = "failed", Held = "held", Skipped = "skipped";
    static readonly string[] Kinds = [Written, Failed, Held, Skipped];

    readonly object gate = new();
    readonly SortedDictionary<string, long[]> buckets = new(StringComparer.Ordinal);   // bucket start -> counts by Kinds
    readonly long[] totals = new long[4];
    string startedAt = Protocol.NowUtc(), lastWrittenAt = "";
    DateTimeOffset lastFlush = DateTimeOffset.MinValue;
    public string NodeId { get; } = nodeId;
    public bool Loaded { get; private set; }

    public static string BucketOf(DateTimeOffset t) { var u = t.UtcDateTime; return new DateTime(u.Year, u.Month, u.Day, u.Hour, u.Minute / BucketMinutes * BucketMinutes, 0, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture); }

    /// <summary>One event: kind is written, failed, held or skipped (gated, or not the group's canonical).</summary>
    public void Record(string kind, DateTimeOffset at)
    {
        int i = Array.IndexOf(Kinds, kind); if (i < 0) throw new ArgumentException("describe progress: unknown kind " + kind);
        lock (gate)
        {
            var key = BucketOf(at); if (!buckets.TryGetValue(key, out var b)) buckets[key] = b = new long[4];
            b[i]++; totals[i]++; if (i == 0) lastWrittenAt = Protocol.Utc(at);
            Trim(at);
        }
    }

    void Trim(DateTimeOffset now) { var cut = BucketOf(now.AddMinutes(-KeepMinutes)); foreach (var k in buckets.Keys.Where(k => string.CompareOrdinal(k, cut) < 0).ToList()) buckets.Remove(k); }

    /// <summary>True when the record should be written now: never written yet in this run, or a minute since the last write.</summary>
    public bool Due(DateTimeOffset now) { lock (gate) return now - lastFlush >= TimeSpan.FromSeconds(FlushSeconds); }
    public void Flushed(DateTimeOffset now) { lock (gate) lastFlush = now; }
    /// <summary>0.13.201: the due check and the mark in ONE lock section: of the lanes that reach the flush together, exactly one gets true and writes (two could both pass Due before either marked).</summary>
    public bool TryBegin(DateTimeOffset now) { lock (gate) { if (now - lastFlush < TimeSpan.FromSeconds(FlushSeconds)) return false; lastFlush = now; return true; } }
    readonly SemaphoreSlim flushing = new(1, 1);   // a forced flush and a due one never write the blob at the same time

    public JsonObject ToJson(DateTimeOffset now, int? left)
    {
        lock (gate)
        {
            Trim(now); var bs = new JsonObject(); foreach (var kv in buckets) bs[kv.Key] = new JsonArray(kv.Value.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
            return new JsonObject
            {
                ["v"] = 1, ["node"] = NodeId, ["version"] = version, ["lanes"] = lanes, ["startedAt"] = startedAt, ["at"] = Protocol.Utc(now), ["bucketMinutes"] = BucketMinutes,
                ["written"] = totals[0], ["failed"] = totals[1], ["held"] = totals[2], ["skipped"] = totals[3], ["lastWrittenAt"] = lastWrittenAt.Length == 0 ? null : lastWrittenAt,
                ["left"] = left, ["buckets"] = bs,
            };
        }
    }

    /// <summary>Continue the totals and buckets of this node's earlier record (a restart does not reset the count).</summary>
    public void Load(JsonObject? doc)
    {
        lock (gate)
        {
            Loaded = true; if (doc == null) return;
            // added to what this run has counted already (the first event is recorded before the first write, which is when the earlier record is read)
            for (int i = 0; i < 4; i++) totals[i] += (long?)doc[Kinds[i]] ?? 0;
            if (lastWrittenAt.Length == 0) lastWrittenAt = (string?)doc["lastWrittenAt"] ?? "";
            if (doc["buckets"] is JsonObject bs) foreach (var kv in bs) if (kv.Value is JsonArray a) { if (!buckets.TryGetValue(kv.Key, out var c)) buckets[kv.Key] = c = new long[4]; for (int i = 0; i < 4 && i < a.Count; i++) c[i] += (long?)a[i] ?? 0; }
        }
    }

    /// <summary>Writes the record (the one write the stage makes outside the entry's own) when it is due, or when forced. Never throws: a failed progress write must not fail a describe job.</summary>
    public async Task FlushAsync(IStore store, Paths paths, int? left, bool force, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow; if (force) Flushed(now); else if (!TryBegin(now)) return;   // the due check and the mark are one step: of lanes arriving together, one writes
        await flushing.WaitAsync(CancellationToken.None);
        try
        {
            if (!Loaded)
              {   // ONE read of this node's own record, at its first write: on a node's first run it does not exist yet (404 is the expected answer: "get?404", not a failed op)
                  BlobContent? b; using (StoreMeter.ExpectAbsent()) b = await store.GetAsync(File(paths, NodeId), ct);
                  Load(b is { } ? JsonNode.Parse(b.Data) as JsonObject : null);
              }
            await store.PutAsync(File(paths, NodeId), System.Text.Encoding.UTF8.GetBytes(ToJson(now, left).ToJsonString()), null, null, false, ct, "application/json");
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("describe progress: not written (" + Redact.Sas(e.Message) + ")"); }
        finally { flushing.Release(); }
    }

    // ------------------------------------------------------------------ the block

    public sealed record NodeRow(string Node, string? Version, int? Lanes, string? At, bool Active);
    /// <param name="Source">"progress" (the nodes' records) or "queue" (derived from the finished and pending describe entries: skipped and gated ones count as done there).</param>
    public sealed record Summary(string Source, long Written, int Written1h, int Written24h, int Failed24h, int Held24h, int? Left, double? RatePerHour, double? EtaHours, List<NodeRow> Nodes);

    static int Sum(JsonObject doc, int kind, DateTimeOffset now, TimeSpan span)
    {
        // a 10-minute bucket counts when it STARTED within the span (so "last hour" is the six buckets from 60 minutes ago, rounded down to the bucket, up to now)
        var cut = BucketOf(now - span); long n = 0;
        if (doc["buckets"] is JsonObject bs) foreach (var kv in bs) if (string.CompareOrdinal(kv.Key, cut) >= 0 && kv.Value is JsonArray a && a.Count > kind) n += (long?)a[kind] ?? 0;
        return (int)n;
    }

    public static double? Eta(int? left, double? ratePerHour) => left is { } l && ratePerHour is > 0 ? Math.Round(l / ratePerHour.Value, 1) : null;

    /// <summary>The block from the nodes' progress records. A node counts as active when its record is under 5 minutes old (it writes at least once a minute while it works).</summary>
    public static Summary Summarize(IReadOnlyList<JsonObject> docs, DateTimeOffset now)
    {
        long written = 0; int w1 = 0, w24 = 0, f24 = 0, h24 = 0; int? left = null; string newest = ""; var rows = new List<NodeRow>();
        foreach (var d in docs)
        {
            written += (long?)d["written"] ?? 0;
            w1 += Sum(d, 0, now, TimeSpan.FromHours(1)); w24 += Sum(d, 0, now, TimeSpan.FromHours(24)); f24 += Sum(d, 1, now, TimeSpan.FromHours(24)); h24 += Sum(d, 2, now, TimeSpan.FromHours(24));
            var at = (string?)d["at"] ?? ""; if (d["left"] != null && string.CompareOrdinal(at, newest) >= 0) { newest = at; left = (int?)d["left"]; }
            bool active = DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && now - t < TimeSpan.FromMinutes(5);
            rows.Add(new NodeRow((string?)d["node"] ?? "?", (string?)d["version"], (int?)d["lanes"], at.Length == 0 ? null : at, active));
        }
        double? rate = w1 > 0 ? w1 : null;
        return new Summary("progress", written, w1, w24, f24, h24, left, rate, Eta(left, rate), rows.OrderBy(r => r.Node, StringComparer.Ordinal).ToList());
    }

    /// <summary>Before any node writes a progress record: the same block from the queue's describe entries (what the engine already holds). "Written" is then every finished describe entry (skipped and gated ones included); held is what is held now.</summary>
    public static Summary FromQueue(IEnumerable<QEntry> describeEntries, IEnumerable<NodeInfo> nodes, DateTimeOffset now)
    {
        long done = 0; int w1 = 0, w24 = 0, f24 = 0, held = 0, left = 0; var nowS = Protocol.Utc(now);
        foreach (var e in describeEntries)
        {
            DateTimeOffset.TryParse(e.FinishedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at); bool has = e.FinishedAt != null;
            if (e.State == "done") { done++; if (has && now - at <= TimeSpan.FromHours(1)) w1++; if (has && now - at <= TimeSpan.FromHours(24)) w24++; }
            else if (e.State == "failed") { if (has && now - at <= TimeSpan.FromHours(24)) f24++; }
            else if (!e.Final) { left++; if (e.Hold != null || (e.Due.Length > 0 && string.CompareOrdinal(e.Due, nowS) > 0)) held++; }
        }
        var rows = nodes.Where(n => n.Stages.Contains("describe") && n.EffectiveState(now) != "offline").OrderBy(n => n.NodeId, StringComparer.Ordinal).Select(n => new NodeRow(n.NodeId, n.Version, n.Workers, n.LastSeen, n.EffectiveState(now) != "offline")).ToList();
        double? rate = w1 > 0 ? w1 : null;
        return new Summary("queue", done, w1, w24, f24, held, left, rate, Eta(left, rate), rows);
    }

    /// <summary>The block for a status: the progress records (one listing of their folder, one read each), else derived from the queue (nothing read).</summary>
    public static async Task<Summary> BuildAsync(IStore store, Paths paths, IReadOnlyList<NodeInfo> nodes, JobQueue queue, DateTimeOffset now, CancellationToken ct)
    {
        var docs = new List<JsonObject>();
        foreach (var b in await store.ListAsync(Dir(paths), false, false, ct))   // ONE listing of this small folder (a record per describe node, written by the stage only): no guessing at node ids, so no 404 per node
            if (b.Name.EndsWith(".json", StringComparison.Ordinal) && await store.GetAsync(b.Name, ct) is { } r && JsonNode.Parse(r.Data) as JsonObject is { } d) docs.Add(d);
        if (docs.Count > 0) return Summarize(docs, now);
        return FromQueue(queue.Read(st => st.Subjects.Values.Select(s => s.Entries.GetValueOrDefault("describe")).Where(e => e != null).Select(e => e!).ToList()), nodes, now);
    }

    public static JsonObject ToJson(Summary s, DateTimeOffset now) => new()
    {
        ["source"] = s.Source, ["written"] = s.Written, ["writtenLastHour"] = s.Written1h, ["writtenLast24h"] = s.Written24h, ["failedLast24h"] = s.Failed24h, [s.Source == "progress" ? "heldLast24h" : "heldNow"] = s.Held24h,
        ["left"] = s.Left, ["ratePerHour"] = s.RatePerHour, ["etaHours"] = s.EtaHours, ["etaAt"] = s.EtaHours is { } h ? Protocol.Utc(now.AddHours(h)) : null,
        ["nodes"] = new JsonArray(s.Nodes.Select(n => (JsonNode)new JsonObject { ["node"] = n.Node, ["version"] = n.Version, ["lanes"] = n.Lanes, ["at"] = n.At, ["active"] = n.Active }).ToArray()),
    };

    static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);
    static string Ago(string? at, DateTimeOffset now) { if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return "?"; var d = now - t; return d.TotalMinutes < 1.5 ? "just now" : d.TotalHours < 1.5 ? $"{(int)d.TotalMinutes}m ago" : d.TotalDays < 1.5 ? $"{(int)d.TotalHours}h ago" : $"{(int)d.TotalDays}d ago"; }

    /// <summary>The block as dense text lines (indexnode status; the phone's block has the same lines).</summary>
    public static List<string> Lines(Summary s, DateTimeOffset now)
    {
        var l = new List<string>();
        if (s.Nodes.Count == 0 && s.Written == 0 && s.Left is null or 0) { l.Add("Describe: no data yet (no describe node has written a progress record, and the queue has no describe entries)"); return l; }
        l.Add(s.Source == "progress" ? "Describe" : "Describe (from the queue: no progress record yet; finished = written + skipped)");
        string eta = s.EtaHours is { } h ? $"{h:0.#} h (~{now.AddHours(h).UtcDateTime:MMM d HH:mm} UTC at {s.RatePerHour:0.#}/h)" : s.Left is 0 ? "done" : "n/a (nothing finished in the last hour)";
        l.Add($"  {(s.Source == "progress" ? "written" : "finished")} {N(s.Written)}   1h {N(s.Written1h)}   24h {N(s.Written24h)}   left {(s.Left is { } x ? N(x) : "?")}   ETA {eta}");
        l.Add($"  failed 24h {N(s.Failed24h)}   {(s.Source == "progress" ? "held 24h" : "held now")} {N(s.Held24h)}");
        foreach (var n in s.Nodes) l.Add($"  node {n.Node}  v{n.Version ?? "?"}  lanes {(n.Lanes is { } ln ? ln.ToString() : "?")}  {(n.Active ? "running" : "idle")}  seen {Ago(n.At, now)}");
        if (s.Nodes.Count == 0) l.Add("  no node running describe");
        return l;
    }
}
