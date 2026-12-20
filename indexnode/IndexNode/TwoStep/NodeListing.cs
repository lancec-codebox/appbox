using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// The `listing` step of the node run (docs/listing-step.md; designs/serverless-processing-flow.md section 2): the first thing a runner node does, behind its VPN exit, before claims and downloads.
/// Stale sources (<c>listedAt</c> older than the freshness setting), in priority order, under a time budget: the source's listing is claimed with a conditional row write (two nodes never list the same channel),
/// listed with yt-dlp, compared with the member rows and written in batches of 100, and <c>listedAt</c> is merged. The listing, the comparison and the write are the walk's own code
/// (<see cref="RefreshStage.ListAboutAsync"/>, <see cref="SourceTable.Compute"/>, <see cref="SourceTable.ApplyAsync"/>); this class only chooses, claims and times.
/// </summary>
public static class ListingStep
{
    public const string ListedAt = "listedAt", ListNode = "listNode", ListUntil = "listUntil", FreshOverride = "listFreshHours";
    public const string RoundPartition = "round";
    public const double DefaultFreshHours = 24, DefaultBudgetMinutes = 10;
    /// <summary>A claim lapses after this (a node that dies mid-listing): well over one source's listing.</summary>
    public static readonly TimeSpan ClaimTtl = TimeSpan.FromMinutes(15);
    static readonly string[] Select = [.. SourceTable.SourceFields, ListedAt, ListNode, ListUntil, FreshOverride];

    public sealed record Options(string Node, string? Round, double FreshHours = DefaultFreshHours, double BudgetMinutes = DefaultBudgetMinutes, bool Dry = false, string? Source = null, int MaxSources = 0);

    public sealed record SourceResult(string Id, string Outcome, int Listed = 0, int New = 0, int Returned = 0, int Unavailable = 0, int Gone = 0, int Rows = 0, int Batches = 0, bool Full = false, string? Error = null, List<string>? Detail = null);

    public sealed record Summary(string Node, string? Round, string At, bool Dry, int Sources, int Stale, int Listed, int Held, int LostClaim, int Failed, bool BudgetStop, int New, int Returned, int Unavailable, int Gone, int Rows, double Seconds, string? RoundRow, List<SourceResult> Results)
    {
        public JsonObject ToJson() => new()
        {
            ["node"] = Node, ["round"] = Round, ["at"] = At, ["dry"] = Dry, ["sources"] = Sources, ["stale"] = Stale, ["listed"] = Listed, ["held"] = Held, ["lostClaim"] = LostClaim, ["failed"] = Failed, ["budgetStop"] = BudgetStop,
            ["new"] = New, ["returned"] = Returned, ["unavailable"] = Unavailable, ["gone"] = Gone, ["rows"] = Rows, ["seconds"] = Math.Round(Seconds, 1), ["roundRow"] = RoundRow,
        };
    }

    static bool TryTime(string? s, out DateTimeOffset t) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out t);

    /// <summary>Is the source due: never listed, or listed longer ago than its own override or the setting?</summary>
    public static bool Stale(TableRow r, DateTimeOffset now, double freshHours)
    {
        if (!TryTime(r.Str(ListedAt), out var at)) return true;
        double h = r.Num(FreshOverride) is double o and > 0 ? o : freshHours;
        return now - at >= TimeSpan.FromHours(h);
    }

    /// <summary>Held by another node's live claim.</summary>
    public static bool HeldByOther(TableRow r, string node, DateTimeOffset now) => !string.IsNullOrEmpty(r.Str(ListNode)) && r.Str(ListNode) != node && TryTime(r.Str(ListUntil), out var u) && u > now;

    /// <summary>The round row: the first node of a workflow run writes it (run id = round id) by a create-only insert (409 = another node was first). Returns "created", "exists" or (dry run) "would create".</summary>
    public static async Task<string> EnsureRoundAsync(IReservableTable table, string round, string node, DateTimeOffset now, bool dry, CancellationToken ct)
    {
        if (dry) return await table.GetAsync(RoundPartition, round, ["startedAt"], ct) != null ? "exists" : "would create";
        var row = new JsonObject { ["id"] = round, ["startedAt"] = Protocol.Utc(now), ["state"] = "started", ["firstNode"] = node, ["runId"] = round.TrimStart('r') };
        return await table.InsertIfAbsentAsync(RoundPartition, round, row, ct) ? "created" : "exists";
    }

    public static async Task<Summary> RunAsync(IReservableTable table, ITools tools, Options o, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        var t0 = clock(); var sw = Stopwatch.StartNew();
        string? roundRow = o.Round != null ? await EnsureRoundAsync(table, o.Round, o.Node, t0, o.Dry, ct) : null;
        var rows = await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", Select, ct);
        var byId = rows.ToDictionary(r => r.RowKey, StringComparer.Ordinal);
        var ordered = TableWalk.Order(rows.Select(r => TableWalk.SrcOf(r.RowKey, TableWalk.ConfigOf(r), r.Str("lastFullAt")))).Select(s => byId[s.Id]).ToList();
        if (o.Source != null) ordered = ordered.Where(r => r.RowKey == o.Source).ToList();
        var stale = ordered.Where(r => Stale(r, t0, o.FreshHours)).ToList();
        var results = new List<SourceResult>(); int held = 0, lost = 0, failed = 0; bool stop = false;
        foreach (var row in stale)
        {
            if (o.MaxSources > 0 && results.Count(r => r.Outcome == "listed") >= o.MaxSources) break;
            var now = clock();
            if ((now - t0).TotalMinutes >= o.BudgetMinutes) { stop = true; break; }
            if (HeldByOther(row, o.Node, now)) { held++; results.Add(new(row.RowKey, "held")); continue; }
            if (!o.Dry)
            {
                var claim = new JsonObject { [ListNode] = o.Node, [ListUntil] = Reservations.Iso(now + ClaimTtl) };
                if (!await table.MergeIfAsync(SourceTable.SourcePartition, row.RowKey, claim, Reservations.ETagOf(row), ct)) { lost++; results.Add(new(row.RowKey, "lost claim")); continue; }
            }
            var r = await ListOneAsync(table, tools, row, Protocol.Utc(now), now, o.Dry, ct);
            if (r.Error != null)
            {
                failed++;
                if (!o.Dry) await table.MergeAsync(SourceTable.SourcePartition, row.RowKey, new JsonObject { [ListNode] = "", [ListUntil] = "", ["lastResult"] = "listing failed: " + r.Error }, ct);
            }
            results.Add(r);
        }
        var done = results.Where(x => x.Outcome == "listed").ToList();
        return new Summary(o.Node, o.Round, Protocol.Utc(t0), o.Dry, ordered.Count, stale.Count, done.Count, held, lost, failed, stop,
            done.Sum(x => x.New), done.Sum(x => x.Returned), done.Sum(x => x.Unavailable), done.Sum(x => x.Gone), done.Sum(x => x.Rows), sw.Elapsed.TotalSeconds, roundRow, results);
    }

    /// <summary>Lists one source (its claim already held) and writes the plan unless dry. A source never listed looks back <c>lookBack</c> uploads of a channel (a partial listing marks nothing missing); every later listing is the full one.
    /// Members the listing shows private/deleted/unavailable, or that miss from two full listings in a row, are marked unavailable with the time; members back are cleared (<see cref="SourceTable.Compute"/>).</summary>
    public static async Task<SourceResult> ListOneAsync(IMediaTable table, ITools tools, TableRow row, string at, DateTimeOffset now, bool dry, CancellationToken ct)
    {
        var id = row.RowKey; var kind = row.Str("kind") ?? (id.StartsWith("pl-", StringComparison.Ordinal) ? "playlist" : "channel");
        try
        {
            var tabs = (row.Str("tabs") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var name = row.Str("name") ?? id; int lookBack = (int)(row.Num("lookBack") ?? 0);
            bool never = string.IsNullOrEmpty(row.Str("lastFullAt"));
            var job = JobDescriptor.NewSource(kind, row.Str("ytId") ?? id, name, row.Str("schedule") ?? "1h", tabs.Length > 0 ? tabs : ["videos"], false, 0, (int)(row.Num("maxHeight") ?? 480));
            int end = never && kind == "channel" && lookBack > 0 ? lookBack : 0;
            var (listed, about) = await RefreshStage.ListAboutAsync(tools, job, end, ct);
            var entries = RefreshStage.FullResult(job, listed, about.Subscribers, now, about).Listed!;
            var known = await SourceTable.ReadMembersAsync(table, id, ct);
            int? prev = row.Num("listed") is double d ? (int)d : null;
            var plan = SourceTable.Compute(known, entries, end == 0, kind, name, at, prev);
            if (about.Subscribers is { } sc && kind == "channel") plan.Source["subscribers"] = sc;
            plan.Source[ListedAt] = at; plan.Source[ListNode] = ""; plan.Source[ListUntil] = "";
            if (!dry)
            {
                await SourceTable.ApplyAsync(table, id, plan, ct);
                if (kind == "channel" && (plan.Gone.Count > 0 || plan.Returned.Count > 0)) await SourceTable.MarkUploadsAsync(table, id, plan.Gone, plan.Returned, at, ct);
            }
            return new SourceResult(id, "listed", plan.Listed, plan.New.Count, plan.Returned.Count, plan.Unavailable.Count + plan.Gone.Count, plan.Gone.Count, plan.Changes.Count, Batches(plan.Changes.Count), plan.Full, null, dry ? Describe(plan, known, entries) : null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new SourceResult(id, "failed", Error: Redact.Sas(e.Message.Length > 300 ? e.Message[..300] : e.Message));
        }
    }

    /// <summary>Dry run: which fields the planned member changes touch (a histogram), and up to 5 samples: planned value against the row now and what the listing says.</summary>
    static List<string> Describe(SourceTable.Plan plan, IReadOnlyDictionary<string, SourceTable.Known> known, IReadOnlyList<ListedEntry> entries)
    {
        var d = new List<string> { $"changes: {plan.Changes.Count} member row(s); new {plan.New.Count}, missed {plan.Missed.Count}, gone {plan.Gone.Count}, returned {plan.Returned.Count}; members in table {known.Count}, listed {plan.Listed}" };
        d.Add("fields touched: " + string.Join(", ", plan.Changes.SelectMany(c => c.Props.Select(p => p.Key)).GroupBy(k => k).OrderByDescending(g => g.Count()).Select(g => g.Key + "=" + g.Count())));
        var byId = entries.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var (rk, props) in plan.Changes.Where(c => !plan.New.Contains(c.RowKey)).Take(5))
        {
            var k = known.GetValueOrDefault(rk); byId.TryGetValue(rk, out var e);
            d.Add($"  {rk}: write {props.ToJsonString()} | row now title={System.Text.Json.JsonSerializer.Serialize(k?.Title)} duration={k?.Duration} pub={k?.Pub}/{k?.PubSource} misses={k?.Misses} gone={k?.GoneAt} | listing title={e?.Title?.Length}ch duration={e?.Duration} pub={e?.Pub}/{e?.PubSource}");
        }
        return d;
    }

    public static int Batches(int changes) => (changes + SourceTable.BatchSize - 1) / SourceTable.BatchSize;

    public static string[] Lines(Summary s)
    {
        var l = new List<string>();
        if (s.RoundRow != null) l.Add($"round {s.Round}: row {s.RoundRow}");
        foreach (var r in s.Results)
        {
            l.Add(r.Outcome switch
            {
                "listed" => $"{r.Id}: {r.Listed} listed{(r.Full ? "" : " (look-back only)")}, {r.New} new, {r.Returned} back, {r.Unavailable} newly unavailable ({r.Gone} gone); {r.Rows} member row(s) in {r.Batches} batch(es) of up to {SourceTable.BatchSize} + 1 source merge",
                "failed" => $"{r.Id}: FAILED {r.Error}",
                _ => $"{r.Id}: {r.Outcome}",
            });
            if (r.Detail != null) l.AddRange(r.Detail);
        }
        l.Add($"listing: {s.Stale} of {s.Sources} source(s) stale; {s.Listed} listed, {s.Held} held by another node, {s.LostClaim} lost the claim, {s.Failed} failed{(s.BudgetStop ? ", time budget reached" : "")}; {s.Rows} member row(s) {(s.Dry ? "would be written (dry run: nothing written)" : "written")}, {s.New} new, {s.Unavailable} newly unavailable, {s.Returned} back, {s.Seconds:0.#} s");
        return [.. l];
    }
}

/// <summary>`indexnode node listing [--dry-run] [--source ID] [--max-sources N] [--node NAME] [--round ID] [--summary FILE]`. Env: INDEXNODE_TABLE_URL + INDEXNODE_TABLE_KEY (or the table SAS), INDEXNODE_LISTING_FRESH_HOURS (24), INDEXNODE_LISTING_BUDGET_MIN (10), GITHUB_RUN_ID (the round id when --round is absent).</summary>
public static class NodeListing
{
    public static async Task<int> RunAsync(Args a)
    {
        var cfg = NodeConfig.Load();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        if (cfg.OpenTable(http) is not IReservableTable table) throw new InvalidOperationException("the media table client cannot make conditional writes");
        double Env(string n, double dflt) => double.TryParse(Environment.GetEnvironmentVariable(n), CultureInfo.InvariantCulture, out var v) && v > 0 ? v : dflt;
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        var round = a.Get("round") ?? (string.IsNullOrEmpty(run) ? null : "r" + run);
        var o = new ListingStep.Options(a.Get("node") ?? cfg.NodeName ?? Environment.MachineName, round, Env("INDEXNODE_LISTING_FRESH_HOURS", ListingStep.DefaultFreshHours), Env("INDEXNODE_LISTING_BUDGET_MIN", ListingStep.DefaultBudgetMinutes),
            a.Has("dry-run"), a.Get("source") is { } s ? PriorityTool.SourceId(s) : null, a.Get("max-sources") is { } m ? int.Parse(m) : 0);
        var sum = await ListingStep.RunAsync(table, new Tools(http, cfg), o, () => DateTimeOffset.UtcNow, default);
        foreach (var l in ListingStep.Lines(sum)) Console.WriteLine(l);
        if (a.Get("summary") is { } f) File.WriteAllText(f, sum.ToJson().ToJsonString());
        return 0;   // a failed source is reported, never a failed node: the downloads go on
    }
}
