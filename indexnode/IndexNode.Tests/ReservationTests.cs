using System.Text.Json.Nodes;

namespace IndexNode.Tests;

/// <summary>`queue claim` / `queue release`: reservations on the member rows (resNode, resRound, resAt, resUntil: the D1 spec's names), taken with a compare-and-swap on the row's ETag.</summary>
public class ReservationTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    static FakeMediaTable Table(params string[] ids)
    {
        var t = new FakeMediaTable(); foreach (var id in ids) t.InsertOrMergeAsync("member-chA", id, new JsonObject { ["firstSeen"] = "2026-01-01T00:00:00.0000000Z" }, default).Wait();
        return t;
    }
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(350);

    [Fact]
    public async Task A_claim_writes_the_four_fields_on_the_member_row_for_the_job_lifetime()
    {
        var t = Table("a", "b", "c");
        var got = await Reservations.ClaimAsync(t, ["a", "b", "c"], 2, "gh-1-1", Ttl, () => T0, "r7", default);
        Assert.Equal(["a", "b"], got.Select(g => g.Id)); Assert.All(got, g => Assert.Equal("chA", g.Source));
        var p = t.Props("member-chA", "a")!;
        Assert.Equal("gh-1-1", (string?)p["resNode"]); Assert.Equal("r7", (string?)p["resRound"]); Assert.Equal("2026-12-19T12:00:00.0000000Z", (string?)p["resAt"]); Assert.Equal("2026-12-19T17:50:00.0000000Z", (string?)p["resUntil"]);   // +350 min
        Assert.Equal("2026-01-01T00:00:00.0000000Z", (string?)p["firstSeen"]);   // the row's other fields are untouched
        Assert.Null(t.Props("member-chA", "c")!["resNode"]);
    }

    [Fact]
    public async Task Two_claimers_never_get_the_same_row_the_loser_of_a_412_takes_the_next_one()
    {
        var t = Table("a", "b", "c"); int raced = 0;
        t.BeforeConditional = (p, r) =>   // the other claimer slips in between our read and our write, once, on row a
        {
            if (r == "a" && raced++ == 0) { var x = t.Props(p, r)!; Reservations.ClaimAsync(t, ["a"], 1, "other", Ttl, () => T0, null, default).GetAwaiter().GetResult(); }
        };
        var mine = await Reservations.ClaimAsync(t, ["a", "b", "c"], 2, "me", Ttl, () => T0, null, default);
        Assert.Equal(["b", "c"], mine.Select(g => g.Id));   // a was lost (412), b and c taken
        Assert.Equal("other", (string?)t.Props("member-chA", "a")!["resNode"]); Assert.True(t.Conflicts >= 1);
        Assert.Equal("me", (string?)t.Props("member-chA", "b")!["resNode"]);
    }

    [Fact]
    public async Task A_held_row_is_skipped_and_an_expired_one_is_claimable_again()
    {
        var t = Table("a", "b");
        await Reservations.ClaimAsync(t, ["a"], 1, "n1", Ttl, () => T0, null, default);
        var now = T0.AddMinutes(349);
        Assert.Equal(["b"], (await Reservations.ClaimAsync(t, ["a", "b"], 2, "n2", Ttl, () => now, null, default)).Select(g => g.Id));   // a is still held at +349
        now = T0.AddMinutes(351);   // past resUntil: a takes over
        var again = await Reservations.ClaimAsync(t, ["a"], 1, "n3", Ttl, () => now, null, default);
        Assert.Equal(["a"], again.Select(g => g.Id)); Assert.Equal("n3", (string?)t.Props("member-chA", "a")!["resNode"]); Assert.Equal("2026-12-19T23:41:00.0000000Z", (string?)t.Props("member-chA", "a")!["resUntil"]);
    }

    [Fact]
    public async Task Gone_and_unavailable_members_are_not_claimed()
    {
        var t = Table("a", "g", "u");
        await t.MergeAsync("member-chA", "g", new JsonObject { ["goneAt"] = "2026-02-01T00:00:00.0000000Z" }, default);
        await t.MergeAsync("member-chA", "u", new JsonObject { ["unavailableAt"] = "2026-02-01T00:00:00.0000000Z" }, default);
        Assert.Equal(["a"], (await Reservations.ClaimAsync(t, ["a", "g", "u"], 5, "n", Ttl, () => T0, null, default)).Select(x => x.Id));
    }

    [Fact]
    public async Task Release_clears_the_three_fields_and_the_round_of_the_named_ids_it_holds_only()
    {
        var t = Table("a", "b", "c");
        await Reservations.ClaimAsync(t, ["a", "b"], 2, "me", Ttl, () => T0, "r1", default); await Reservations.ClaimAsync(t, ["c"], 1, "other", Ttl, () => T0, null, default);
        Assert.Equal(1, await Reservations.ReleaseAsync(t, "me", ["a", "c"], default));   // c is the other node's: untouched
        var a = t.Props("member-chA", "a")!; foreach (var f in Reservations.Fields) Assert.Null(a[f]);
        Assert.Equal("2026-01-01T00:00:00.0000000Z", (string?)a["firstSeen"]);   // the row's own fields stay
        Assert.Equal("me", (string?)t.Props("member-chA", "b")!["resNode"]); Assert.Equal("other", (string?)t.Props("member-chA", "c")!["resNode"]);
        Assert.Equal(1, await Reservations.ReleaseAsync(t, "me", null, default));   // no ids: all of this node's
        Assert.Null(t.Props("member-chA", "b")!["resNode"]);
        Assert.Equal(["a"], (await Reservations.ClaimAsync(t, ["a"], 1, "n9", Ttl, () => T0, null, default)).Select(g => g.Id));   // and a released row is claimable at once
    }

    [Fact]
    public async Task The_REST_client_sends_If_Match_with_the_etag_and_a_412_means_the_row_was_taken()
    {
        var f = new FakeMediaTable(); await f.InsertOrMergeAsync("member-chA", "a", new JsonObject { ["x"] = 1 }, default);
        var rest = FakeTableHttp.Rest(f, new StoreMeter(), out var h);
        var got = await Reservations.ClaimAsync(rest, ["a"], 1, "me", Ttl, () => T0, null, default);
        Assert.Equal(["a"], got.Select(g => g.Id)); Assert.Equal("me", (string?)f.Props("member-chA", "a")!["resNode"]);
        var stale = await rest.GetAsync("member-chA", "a", null, default); await f.MergeAsync("member-chA", "a", new JsonObject { ["y"] = 2 }, default);   // someone writes the row: our etag is stale
        Assert.False(await rest.MergeIfAsync("member-chA", "a", new JsonObject { ["resNode"] = "late" }, Reservations.ETagOf(stale!), default));
        Assert.Equal("me", (string?)f.Props("member-chA", "a")!["resNode"]);
        Assert.Equal(1, await Reservations.ReleaseAsync(rest, "me", ["a"], default)); Assert.Null(f.Props("member-chA", "a")!["resNode"]); Assert.Equal(2, (int?)f.Props("member-chA", "a")!["y"]);
    }

    [Fact]
    public void The_release_ids_file_is_a_list_of_ids_or_of_id_objects()
    {
        Assert.Equal(["a", "b"], QueueCommand.ReleaseIds("""["a","b"]""")); Assert.Equal(["a", "b"], QueueCommand.ReleaseIds("""[{"id":"a","reason":"drained"},{"id":"b"}]"""));
    }
}
