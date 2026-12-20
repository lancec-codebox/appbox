using System.Text.Json.Nodes;

namespace IndexNode.Tests;

public class ListingStepTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 20, 18, 30, 0, TimeSpan.Zero);
    static string Id(int i) => "v" + i.ToString("D10");   // 11 chars
    static string Url(string yt) => $"https://www.youtube.com/channel/{yt}/videos";
    static string Lines(int n, Func<int, string>? avail = null) => string.Concat(Enumerable.Range(0, n).Select(i => $"{Id(i)}\tUCx\tChan\t3000\t{avail?.Invoke(i) ?? "public"}\t20261201\tNA\tTitle {i}\n"));

    sealed class Rig
    {
        public FakeMediaTable Table = new(); public DateTimeOffset Now = T0; public int Calls; public TimeSpan PerCall = TimeSpan.Zero;
        public Dictionary<string, string> Listings = new(); public List<string> Asked = [];
        public Tools Tools => new(new HttpClient()) { YtDlpOverride = (args, _, _) => { Calls++; Asked.Add(args[^1]); Now += PerCall; return Task.FromResult(new ProcResult(0, Listings.GetValueOrDefault(args[^1], ""), "")); } };
        public Task Source(string id, int pri, string? listedAt = null, bool halted = false, double? fresh = null)
        {
            var p = new JsonObject { ["kind"] = "channel", ["name"] = "n" + id, ["priority"] = pri, ["ytId"] = id, ["tabs"] = "videos", ["halted"] = halted, ["lookBack"] = 0, ["lastFullAt"] = listedAt ?? "" };
            if (listedAt != null) p[ListingStep.ListedAt] = listedAt;
            if (fresh != null) p[ListingStep.FreshOverride] = fresh;
            return Table.InsertOrMergeAsync("source", id, p, default);
        }
        public Task<ListingStep.Summary> Run(ListingStep.Options? o = null) => ListingStep.RunAsync(Table, Tools, o ?? new("n1", null), () => Now, default);
        public async Task<TableRow?> Row(string p, string r) => await Table.GetAsync(p, r, null, default);
    }

    [Fact]
    public async Task Only_stale_sources_are_listed_in_priority_order_and_a_per_source_override_wins()
    {
        var r = new Rig();
        await r.Source("UCold", 1, "2026-12-19T10:00:00Z");           // 32 h old: stale
        await r.Source("UCnew", 9);                                    // never listed: stale, higher priority
        await r.Source("UCfresh", 5, "2026-12-20T10:00:00Z");          // 8.5 h: fresh
        await r.Source("UCover", 7, "2026-12-20T10:00:00Z", fresh: 6); // 8.5 h but a 6 h override: stale
        await r.Source("UChalt", 8, halted: true);                     // halted: never
        var s = await r.Run();
        Assert.Equal(["UCnew", "UCover", "UCold"], s.Results.Select(x => x.Id).ToArray());
        Assert.Equal(3, s.Listed); Assert.Equal(4, s.Sources); Assert.Equal(3, s.Stale);
        Assert.Equal([Url("UCnew"), Url("UCover"), Url("UCold")], r.Asked);
    }

    [Fact]
    public async Task A_time_budget_stops_before_the_next_source()
    {
        var r = new Rig { PerCall = TimeSpan.FromMinutes(4) };
        for (int i = 0; i < 6; i++) await r.Source("UC" + i, 10 - i);
        var s = await r.Run(new("n1", null, BudgetMinutes: 10));
        Assert.Equal(3, s.Listed); Assert.True(s.BudgetStop);   // started at 0, 4, 8 min; at 12 the budget is spent
    }

    [Fact]
    public async Task A_listing_of_250_new_members_is_three_batches_of_at_most_100_plus_one_source_merge_and_listedAt_is_merged()
    {
        var r = new Rig(); await r.Source("UCa", 1); r.Listings[Url("UCa")] = Lines(250);
        int b0 = r.Table.Batches;
        var s = await r.Run();
        Assert.Equal(250, s.New); Assert.Equal(3, r.Table.Batches - b0);
        Assert.Equal(250, (await r.Table.QueryAsync("PartitionKey eq 'member-UCa'", null, default)).Count);
        var row = (await r.Row("source", "UCa"))!;
        Assert.Equal(Protocol.Utc(T0), row.Str(ListingStep.ListedAt)); Assert.Equal(250, row.Num("listed")); Assert.Equal("", row.Str(ListingStep.ListNode));
        Assert.Equal(0, (await r.Run()).Stale);   // fresh now: a second node finds nothing in one query
    }

    [Fact]
    public async Task A_source_claimed_by_another_node_is_skipped_and_a_lost_claim_race_lists_nothing()
    {
        var r = new Rig(); await r.Source("UCheld", 9); await r.Source("UCrace", 5);
        await r.Table.MergeAsync("source", "UCheld", new JsonObject { [ListingStep.ListNode] = "other", [ListingStep.ListUntil] = Reservations.Iso(T0.AddMinutes(10)) }, default);
        r.Table.BeforeConditional = (p, k) => { if (k == "UCrace") { r.Table.BeforeConditional = null; r.Table.MergeAsync(p, k, new JsonObject { [ListingStep.ListNode] = "other", ["x"] = 1 }, default).Wait(); } };
        var s = await r.Run();
        Assert.Equal(1, s.Held); Assert.Equal(1, s.LostClaim); Assert.Equal(0, s.Listed); Assert.Empty(r.Asked);
    }

    [Fact]
    public async Task An_expired_claim_of_another_node_is_taken_over()
    {
        var r = new Rig(); await r.Source("UCa", 1); r.Listings[Url("UCa")] = Lines(3);
        await r.Table.MergeAsync("source", "UCa", new JsonObject { [ListingStep.ListNode] = "dead", [ListingStep.ListUntil] = Reservations.Iso(T0.AddMinutes(-1)) }, default);
        Assert.Equal(1, (await r.Run()).Listed);
    }

    [Fact]
    public async Task A_dry_run_lists_but_claims_and_writes_nothing()
    {
        var r = new Rig(); await r.Source("UCa", 1); r.Listings[Url("UCa")] = Lines(120);
        int w = r.Table.Requests - r.Table.Queries - r.Table.Gets;
        var s = await r.Run(new("n1", "r123", Dry: true));
        Assert.Equal(120, s.New); Assert.Equal(120, s.Rows); Assert.Equal("would create", s.RoundRow);
        Assert.Equal(w, r.Table.Requests - r.Table.Queries - r.Table.Gets);
        Assert.Contains("would be written (dry run: nothing written)", ListingStep.Lines(s).Last());
    }

    [Fact]
    public async Task A_failing_listing_is_reported_releases_the_claim_and_never_throws()
    {
        var r = new Rig(); await r.Source("UCa", 1);
        var tools = new Tools(new HttpClient()) { YtDlpOverride = (_, _, _) => Task.FromResult(new ProcResult(1, "", "ERROR: blocked")) };
        var s = await ListingStep.RunAsync(r.Table, tools, new("n1", null), () => r.Now, default);
        Assert.Equal(1, s.Failed); Assert.Equal(0, s.Rows);
        var row = (await r.Row("source", "UCa"))!; Assert.Equal("", row.Str(ListingStep.ListNode)); Assert.Contains("listing failed", row.Str("lastResult"));
        Assert.Null(row.Str(ListingStep.ListedAt));   // still stale: the next node tries again
    }

    [Fact]
    public async Task Private_members_are_marked_unavailable_missing_ones_after_two_listings_and_returned_ones_are_cleared()
    {
        var r = new Rig(); await r.Source("UCa", 1);
        r.Listings[Url("UCa")] = Lines(5);
        await r.Run();                                                                 // first look: 5 members
        r.Now = T0.AddHours(25); r.Listings[Url("UCa")] = Lines(4, i => i == 1 ? "private" : "public");   // id4 missing once, id1 private
        var s2 = await r.Run();
        var m1 = (await r.Row("member-UCa", Id(1)))!; Assert.False(string.IsNullOrEmpty(m1.Str("unavailableAt"))); Assert.Equal(1, s2.Unavailable);
        Assert.Equal(1, (await r.Row("member-UCa", Id(4)))!.Num("misses"));
        r.Now = T0.AddHours(50); var s3 = await r.Run();                               // id4 missing twice: gone and unavailable
        var m4 = (await r.Row("member-UCa", Id(4)))!; Assert.False(string.IsNullOrEmpty(m4.Str("goneAt"))); Assert.False(string.IsNullOrEmpty(m4.Str("unavailableAt"))); Assert.Equal(1, s3.Gone);
        r.Now = T0.AddHours(75); r.Listings[Url("UCa")] = Lines(5);                    // everything public again
        await r.Run();
        var back = (await r.Row("member-UCa", Id(4)))!; Assert.True(string.IsNullOrEmpty(back.Str("goneAt"))); Assert.Equal(0, back.Num("misses"));
    }

    [Fact]
    public async Task An_unchanged_listing_writes_no_member_rows_and_one_source_merge()
    {
        var r = new Rig(); await r.Source("UCa", 1); r.Listings[Url("UCa")] = Lines(30);
        await r.Run();
        r.Now = T0.AddHours(25); int before = r.Table.Requests - r.Table.Queries - r.Table.Gets; int b0 = r.Table.Batches;
        var s = await r.Run();
        Assert.Equal(1, s.Listed); Assert.Equal(0, s.Rows); Assert.Equal(0, r.Table.Batches - b0); Assert.Equal(0, s.New);
        // claim merge + the single source merge (listedAt): nothing else is written
        Assert.Equal(before + 2, r.Table.Requests - r.Table.Queries - r.Table.Gets);
        Assert.Equal(Protocol.Utc(r.Now), (await r.Row("source", "UCa"))!.Str(ListingStep.ListedAt));
    }

    [Fact]
    public async Task The_first_node_writes_the_round_row_and_later_nodes_find_it()
    {
        var r = new Rig();
        Assert.Equal("created", await ListingStep.EnsureRoundAsync(r.Table, "r777", "n1", T0, false, default));
        Assert.Equal("exists", await ListingStep.EnsureRoundAsync(r.Table, "r777", "n2", T0.AddMinutes(1), false, default));
        var row = (await r.Row("round", "r777"))!;
        Assert.Equal("n1", row.Str("firstNode")); Assert.Equal(Protocol.Utc(T0), row.Str("startedAt")); Assert.Equal("started", row.Str("state")); Assert.Equal("777", row.Str("runId"));
    }

    [Fact]
    public async Task Two_nodes_starting_together_write_one_round_row_and_exactly_one_creates_it()
    {
        var r = new Rig();
        var res = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => ListingStep.EnsureRoundAsync(r.Table, "r5", "n" + i, T0, false, default))));
        Assert.Equal(1, res.Count(x => x == "created")); Assert.Equal(7, res.Count(x => x == "exists"));
    }

    [Fact]
    public async Task The_node_status_has_schema_node_round_listing_and_work()
    {
        var r = new Rig(); await r.Source("UCa", 1); r.Listings[Url("UCa")] = Lines(3);
        var sum = await r.Run(new("n1", "r9"));
        var j = JobCommand.BuildNodeStatus("n1", "r9", T0, sum.ToJson(), 7, 2, "0.13.224");
        Assert.Equal(1, (int)j["schema"]!); Assert.Equal("n1", (string?)j["node"]); Assert.Equal("r9", (string?)j["round"]); Assert.Equal(Protocol.Utc(T0), (string?)j["at"]);
        Assert.Equal(1, (int)j["listing"]!["listed"]!); Assert.Equal(3, (int)j["listing"]!["new"]!); Assert.Equal(7, (int)j["work"]!["done"]!);
        Assert.Null(JobCommand.BuildNodeStatus("n1", null, T0, null, null, null, null)["work"]);
        Assert.True(j.ToJsonString().Length < 2000);
    }
}
