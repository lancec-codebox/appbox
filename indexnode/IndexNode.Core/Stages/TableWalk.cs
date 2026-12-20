using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.134 the walk from the table (owner, 2026-12-02): "all of this information comes from Azure Table. The queue is tracking activity, not things in the pending state."
/// <para>Every source has a row in partition <c>source</c> (its settings beside the counts of its last full listing); its videos are its member rows. The download service keeps both in memory
/// (the source rows all, since the table cannot sort; the members of the sources at the head of the walk) and, when a node asks for work, walks the sources in priority order and takes the members
/// no stage was ever started on, newest first. An upload enters the queue at that moment, not before. A source with no full listing is seen in the same walk: it is listed first.</para>
/// <para>What is taken of a source: a playlist's members all; a channel's newest <c>lookBack</c> (100 unless the source says more), so a channel's back catalogue does not become work,
/// (2026-12-16: the full queue holds only active work. A member with no subject in the queue IS a waiting member; the walk makes its subject when a node takes it. The look-back no longer limits the walk: since 2026-12-06 every listed member is to be queued, so nothing keeps a member beyond it out.)
/// Of those, the ones still on YouTube and at least <see cref="SourceAdmin.MinMinutes"/> minutes long (a member with no length is left until a listing gives one).
/// Pacing is unchanged: the window is <see cref="SourceWalk.Window"/> items, and an item reaches the work queue only when a node claims it (DownloadService.HandOutSampleAsync).</para>
/// </summary>
public static class TableWalk
{
    /// <summary>The settings of a source as its row holds them (<see cref="SourceTable.ConfigFields"/>), and when it was last listed in full.</summary>
    public sealed record Src(string Id, SourceWalk.Key Key, string? Kind, string? Name, int Priority, bool Halted, string? LastFullAt, int LookBack, int MaxHeight, string? YtId)
    {
        public bool NeverListed => string.IsNullOrEmpty(LastFullAt);
    }

    /// <summary>One upload the walk would hand out next: <paramref name="NewJob"/> is the entry to make when the queue has none (it is made when the upload is handed out; an existing entry is used as it is).</summary>
    public sealed record Item(string Id, string Source, SourceWalk.Key Key, string? Pub, JobDescriptor? NewJob, int Priority);
    public sealed record SourceStep(Src Source, int Members, int Eligible, int Open, bool Read);
    public sealed record Window(List<Item> Items, List<SourceStep> Steps, SourceWalk.Key? Reach, bool All, int Reads);

    /// <summary>What the queues say about a member (2026-12-16): <see cref="Waiting"/> = no subject in the full queue (it is made when a node takes the member), or a lone pending sample that is ready (a retry; used as it is);
    /// <see cref="Started"/> = a stage was started (done, running, held, turned down, a retry not due yet: not the walk's now).</summary>
    public enum State { Waiting, Started }

    /// <summary>The state of a member from its subject in the full queue (null: none). <paramref name="elsewhere"/>: the work or processing queue has it. <paramref name="now"/>: a storage time.</summary>
    public static State StateOf(QSubject? sub, bool elsewhere, string now) =>
        elsewhere ? State.Started
        : sub == null ? State.Waiting
        : sub.ClaimBy == null && sub.Entries.Count == 1 && sub.Entries.GetValueOrDefault("sample") is { State: "pending", Hold: null } sm && string.CompareOrdinal(sm.Due, now) <= 0 ? State.Waiting : State.Started;

    /// <summary>Do the row's settings differ from the wanted ones in any property the wanted ones name?</summary>
    public static bool Differs(JsonObject want, JsonObject have) => want.Any(kv => (kv.Value?.ToJsonString() ?? "null") != (have[kv.Key]?.ToJsonString() ?? "null"));

    /// <summary>The settings of a source for its row, from its entry in the queue (where the commands still write them).</summary>
    public static JsonObject ConfigOf(string id, QEntry refresh)
    {
        var cfg = Make(id, refresh); return cfg;
    }
    static JsonObject Make(string id, QEntry refresh)
    {
        var j = refresh.Job; bool halted = SourceWalk.IsHalted(refresh); bool playlist = j?.Kind == "playlist" || id.StartsWith("pl-", StringComparison.Ordinal);
        return new JsonObject
        {
            ["kind"] = playlist ? "playlist" : "channel", ["name"] = j?.Name ?? id, ["priority"] = SourceWalk.PriorityOf(refresh), ["url"] = SourceAdmin.UrlOf(j, id), ["ytId"] = j?.Id ?? (id.Length > 3 ? id[3..] : id),
            ["tabs"] = string.Join(",", j?.Tabs ?? []), ["schedule"] = j?.Schedule ?? j?.Every ?? "", ["trusted"] = j?.Trusted == true, ["halted"] = halted, ["haltReason"] = halted ? refresh.LastError ?? "" : "",
            ["lookBack"] = playlist ? 0 : Math.Max(RefreshStage.ChannelFirstList, j?.Backfill ?? 0), ["maxHeight"] = j?.MaxHeight ?? 480,
            ["verdict"] = j?.Verdict ?? "", ["verdictAt"] = j?.VerdictAt ?? "", ["verdictReason"] = j?.VerdictReason ?? "", ["verdictModel"] = j?.VerdictModel ?? "", ["verdictCap"] = j?.VerdictCap ?? "", ["verdictBy"] = j?.VerdictBy ?? "", ["verdictAiHeld"] = j?.VerdictAiHeld, ["verdictAiProbed"] = j?.VerdictAiProbed, ["verdictSample"] = j?.VerdictSample ?? 0,
        };
        // the subscriber count is written to the row by the listing that brings it (the row is its home); the queue's entry is not asked for it
    }

    /// <summary>The same settings as a row holds them (a row written before 0.13.134 has none: the defaults), so the two can be compared.</summary>
    public static JsonObject ConfigOf(TableRow r) => new()
    {
        ["kind"] = r.Str("kind") ?? "", ["name"] = r.Str("name") ?? "", ["priority"] = (int)(r.Num("priority") ?? 0), ["url"] = r.Str("url") ?? "", ["ytId"] = r.Str("ytId") ?? "",
        ["tabs"] = r.Str("tabs") ?? "", ["schedule"] = r.Str("schedule") ?? "", ["trusted"] = r.Bool("trusted") ?? false, ["halted"] = r.Bool("halted") ?? false, ["haltReason"] = r.Str("haltReason") ?? "",
        ["subscribers"] = (long)(r.Num("subscribers") ?? 0), ["lookBack"] = (int)(r.Num("lookBack") ?? 0), ["maxHeight"] = (int)(r.Num("maxHeight") ?? 480),
        ["verdict"] = r.Str("verdict") ?? "", ["verdictAt"] = r.Str("verdictAt") ?? "", ["verdictReason"] = r.Str("verdictReason") ?? "", ["verdictModel"] = r.Str("verdictModel") ?? "", ["verdictCap"] = r.Str("verdictCap") ?? "", ["verdictBy"] = r.Str("verdictBy") ?? "", ["verdictAiHeld"] = r.Num("verdictAiHeld"), ["verdictAiProbed"] = r.Num("verdictAiProbed"), ["verdictSample"] = (int)(r.Num("verdictSample") ?? 0),
    };

    public static Src SrcOf(string id, JsonObject config, string? lastFullAt)
    {
        string kind = (string?)config["kind"] ?? ""; int pri = (int?)config["priority"] ?? 0; long subs = (long?)config["subscribers"] ?? 0;
        return new Src(id, new SourceWalk.Key(pri, kind == "playlist" ? 1 : 2, subs, id), kind, (string?)config["name"], pri, (bool?)config["halted"] ?? false, lastFullAt, (int?)config["lookBack"] ?? 0, (int?)config["maxHeight"] ?? 480, (string?)config["ytId"]);
    }

    /// <summary>The sources in walk order (halted ones left out).</summary>
    public static List<Src> Order(IEnumerable<Src> sources) => sources.Where(s => !s.Halted).OrderBy(s => s.Key).ToList();

    /// <summary>Is the length one the walk takes (known, at least <see cref="SourceAdmin.MinMinutes"/> minutes)?</summary>
    public static bool LongEnough(double? duration) => duration is { } d && d >= SourceAdmin.MinMinutes * 60;

    /// <summary>
    /// The members of a source the walk takes, newest first: not gone, not marked unavailable, long enough (a member with no length is left until a listing gives one). 2026-12-16: no look-back any more
    /// (see the class summary); <paramref name="state"/> is kept for callers and is not consulted.
    /// </summary>
    public static List<SourceTable.Known> Eligible(Src s, IEnumerable<SourceTable.Known> members, Func<string, State>? state = null) =>
        members.Where(k => !k.Gone && !k.IsUnavailable && LongEnough(k.Duration)).OrderByDescending(k => k.Pub ?? "", StringComparer.Ordinal).ThenBy(k => k.Id, StringComparer.Ordinal).ToList();

    public static JobDescriptor JobOf(Src s, SourceTable.Known k, string at)
    {
        var d = JobDescriptor.NewDownload("https://www.youtube.com/watch?v=" + k.Id, s.MaxHeight, null);
        d.Stage = "sample"; d.Source = s.Id; d.Sources = [s.Id]; d.AddedAt = at; d.Priority = s.Priority; d.Title = k.Title; d.Duration = k.Duration; d.Pub = k.Pub; d.PubSource = k.PubSource;
        d.ChannelId = k.ChannelId ?? (s.Kind == "channel" ? s.YtId : null);
        return d;
    }

    /// <summary>
    /// The next <paramref name="size"/> uploads of the walk. Sources are taken in order; a source never listed in full has no members to take (it is listed first: see the steps) and the walk goes on
    /// to the next one meanwhile, but not far: it stops at the <paramref name="maxUnlisted"/>-th source that waits for its first listing (owner, 2026-12-02: "the walk should just go source by source.
    /// It shouldn't need to walk through all of the sources"), so only a few listings are ever asked for ahead. A never-listed source that cannot be listed now (<paramref name="listable"/> says no:
    /// its listing failed for good, or was tried a short while ago) is passed over; a source whose members are not in memory is read (<paramref name="members"/>), at most <paramref name="maxReads"/> of them in one call: when that is used up the
    /// window stops there and the next call goes on (a batch never holds an upload ahead of one that was not read yet).
    /// </summary>
    /// <param name="members">The source's member rows; the second value says whether it had to be read from the table.</param>
    public static async Task<Window> NextAsync(IReadOnlyList<Src> ordered, Func<Src, Task<(IReadOnlyCollection<SourceTable.Known> Members, bool Read)>> members, Func<string, State> state, string at, int size, int maxReads,
        int maxUnlisted = SourceWalk.ListingsAhead, Func<Src, bool>? listable = null)
    {
        var items = new List<Item>(); var steps = new List<SourceStep>(); int reads = 0, unlisted = 0; SourceWalk.Key? reach = null; bool all = true;
        foreach (var s in ordered)
        {
            if (items.Count >= size) { all = false; break; }
            reach = s.Key;
            if (s.NeverListed)
            {
                if (listable != null && !listable(s)) continue;
                steps.Add(new SourceStep(s, 0, 0, 0, false));
                if (++unlisted >= maxUnlisted) { all = false; break; }   // the walk waits here for these listings
                continue;
            }
            var (mem, read) = await members(s); if (read) reads++;
            var el = Eligible(s, mem, state); int open = 0;
            foreach (var k in el)
            {
                var st = state(k.Id); if (st == State.Started) continue;
                open++;
                if (items.Count < size) items.Add(new Item(k.Id, s.Id, s.Key, k.Pub, JobOf(s, k, at), s.Priority));   // the entry to make if the queue has none (HandOutSampleAsync)
            }
            if (open > 0 || read) steps.Add(new SourceStep(s, mem.Count, el.Count, open, read));
            if (reads >= maxReads && items.Count < size) { all = false; break; }
        }
        return new Window(items, steps, reach, all, reads);
    }
}
