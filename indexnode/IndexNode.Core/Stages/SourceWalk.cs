namespace IndexNode;

/// <summary>
/// 0.13.128 the source walk (owner, 2026-12-01; drama-index designs/source-walk.md): "we go through the list of sources in priority order and grab the remaining uploads ... from that source",
/// so the order is decided by the SOURCE of an upload, not by a priority stamped on each upload. In walk mode (control <c>download-source walk</c>) the download service orders everything it
/// hands out by the place of the upload's source in the walk, then newest first within the source; a source is listed when the walk reaches it (its first full listing, or a listing that is due), before its uploads.
/// The walk goes source by source: nothing is listed ahead for sources further down.
/// <para>The order of sources: halted ones are out; higher priority first; at equal priority a single video, then a playlist, then a channel; among channels more subscribers first
/// (once a listing has recorded them); then the id, so the order is stable.</para>
/// <para>An upload belongs to the sources its queue entries record; one in several sources goes with the best-placed of them. An upload added by hand (its own priority, or a priority set on it)
/// is a source of one video with that priority: it leaves the walk when it is finished. An upload that records no source keeps the priority stamped on it and comes after the channels of that priority;
/// one whose recorded sources are all halted or gone comes last.</para>
/// </summary>
public static class SourceWalk
{
    public const string Mode = "walk", Queue = "queue";
    /// <summary>The samples kept on the work queue in walk mode (not its max): a short window keeps what waits there the head of the walk.</summary>
    public const int Window = 200;
    /// <summary>How many listings of sources the walk has reached may wait at once.</summary>
    public const int ListingsAhead = 5;
    const int Video = 0, Playlist = 1, Channel = 2, Unknown = 3;

    /// <summary>A place in the walk; smaller is earlier.</summary>
    public readonly record struct Key(int Priority, int Kind, long Subscribers, string Id) : IComparable<Key>
    {
        public int CompareTo(Key o) => Priority != o.Priority ? o.Priority.CompareTo(Priority) : Kind != o.Kind ? Kind.CompareTo(o.Kind) : Subscribers != o.Subscribers ? o.Subscribers.CompareTo(Subscribers) : string.CompareOrdinal(Id, o.Id);
        public static readonly Key Last = new(int.MinValue, Unknown, 0, "");
    }
    public sealed record Source(string Id, Key Key, string? Kind, string? Name, bool ListingDue, bool NeverListed = false);
    /// <summary>A source whose first full listing did not come back full (an older node, the phone's old plugin) is not asked again before this long.</summary>
    public static readonly TimeSpan ListAgain = TimeSpan.FromHours(24);
    public sealed record Step(Source Source, int Waiting, int Ready, string? Newest);

    public static bool IsHalted(QEntry refresh) => refresh.State == "failed" && (refresh.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false);
    static bool Due(QEntry e, string now) => e.State == "pending" && e.Hold == null && string.CompareOrdinal(e.Due, now) <= 0;

    /// <summary>The priority of a source: its job's; the 500 a listing asked for by hand carries on the entry is not the source's priority.</summary>
    public static int PriorityOf(QEntry refresh) => refresh.Job?.Priority ?? (refresh.Priority == Protocol.RefreshNowPriority ? 0 : refresh.Priority);

    /// <summary>Every source (halted ones left out) with its place.</summary>
    public static Dictionary<string, Source> Sources(QueueState st, string nowUtc)
    {
        var d = new Dictionary<string, Source>(StringComparer.Ordinal);
        foreach (var s in st.Subjects.Values)
        {
            if (!s.Entries.TryGetValue("refresh", out var e) || IsHalted(e)) continue; var j = e.Job;
            d[s.Id] = new Source(s.Id, new Key(PriorityOf(e), j?.Kind == "playlist" ? Playlist : Channel, j?.Subscribers ?? 0, s.Id), j?.Kind, j?.Name, s.ClaimBy == null && Due(e, nowUtc), j?.ListedFull == null);
        }
        return d;
    }

    /// <summary>The sources still to be listed in full for the first time, in walk order: not halted, not failed for good, not running, not asked for already, and not tried since <paramref name="notSinceUtc"/>.
    /// 0.13.131 (owner, 2026-12-02: "the walk should just go source by source. It shouldn't need to walk through all of the sources"): only the sources the walk has reached, those at or before
    /// <paramref name="reach"/> (the place of the last upload in the work queue's window); null: every source (nothing waits ahead of them).</summary>
    /// <param name="neverListed">0.13.134: who was never listed in full, when the table says (its source rows' last full listing); null: what the source's queue job records.</param>
    public static IEnumerable<string> FirstListings(QueueState st, string nowUtc, string notSinceUtc, Key? reach = null, Func<string, bool>? neverListed = null) =>
        Sources(st, nowUtc).Values.Where(x => (neverListed?.Invoke(x.Id) ?? x.NeverListed) && (reach == null || x.Key.CompareTo(reach.Value) <= 0) && st.Get(x.Id) is { ClaimBy: null } s && s.Entries["refresh"] is var e && e.State != "failed" && e.Hold == null && !(e.State == "pending" && e.Priority >= Protocol.RefreshNowPriority)
            && string.CompareOrdinal(e.Job?.LastPolled ?? "", notSinceUtc) < 0).OrderBy(x => x.Key).Select(x => x.Id);

    /// <summary>The sources an upload came from: what any of its entries' jobs records (the download made after a sample check does not repeat it; the sample entry beside it does).</summary>
    public static IEnumerable<string> SourcesOf(QSubject s) => s.Entries.Values.SelectMany(e => (e.Job?.Sources ?? []).Append(e.Job?.Source)).Where(x => x != null).Distinct()!;

    /// <summary>The upload's place: the best of its sources' and its own (added by hand); <see cref="Key.Last"/>-like (its stamped priority, after the channels) when it records none.</summary>
    public static Key KeyOf(QSubject s, IReadOnlyDictionary<string, Source> sources)
    {
        Key? best = null; bool recorded = false;
        foreach (var src in SourcesOf(s)) { recorded = true; if (sources.TryGetValue(src, out var x) && (best == null || x.Key.CompareTo(best.Value) < 0)) best = x.Key; }
        foreach (var e in s.Entries.Values)
            if (e.Stage is "sample" or "download" or "check" && (e.Job?.OwnPriority ?? (e.Job?.Explicit == true ? e.Priority : (int?)null)) is { } own && new Key(own, Video, 0, s.Id) is var k && (best == null || k.CompareTo(best.Value) < 0)) best = k;
        if (best == null && recorded) return Key.Last;   // every source it records is halted or gone: after everything else
        return best ?? new Key(s.Entries.Values.Where(e => !e.Final && e.Stage is "sample" or "download" or "check").Select(e => e.Priority).DefaultIfEmpty(0).Max(), Unknown, 0, "");
    }

    /// <summary>The order of two uploads in the walk: their sources' places, then newest first, then the id.</summary>
    public static int Compare((Key Key, string? Pub, string Id) a, (Key Key, string? Pub, string Id) b) =>
        a.Key.CompareTo(b.Key) is var c and not 0 ? c : string.CompareOrdinal(b.Pub ?? "", a.Pub ?? "") is var p and not 0 ? p : string.CompareOrdinal(a.Id, b.Id);

    /// <summary>
    /// The walk as it stands, in order: every source with uploads waiting (a sample to take, or a download ready) or a listing due, then one step for the uploads added by hand
    /// (id "(added by hand)") and one for those that record no source ("(no source recorded)"), each where its best upload falls.
    /// </summary>
    public static List<Step> Plan(QueueState st, string nowUtc)
    {
        var sources = Sources(st, nowUtc); var acc = new Dictionary<string, (Source S, int W, int R, string? N)>(StringComparer.Ordinal);
        foreach (var x in sources.Values.Where(x => x.ListingDue)) acc[x.Id] = (x, 0, 0, null);
        foreach (var s in st.Subjects.Values)
        {
            if (s.Entries.ContainsKey("refresh") || s.ClaimBy != null) continue;
            bool sample = s.Entries.GetValueOrDefault("sample") is { } sm && Due(sm, nowUtc), ready = !sample && s.Entries.GetValueOrDefault("download") is { } dl && Due(dl, nowUtc) && (s.Entries.ContainsKey("sample") || s.Entries.ContainsKey("check"));
            if (!sample && !ready) continue;
            var key = KeyOf(s, sources); var pub = s.Pub ?? s.Entries.Values.Select(e => e.Job?.Pub).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            var src = key.Kind == Video ? new Source("(added by hand)", key, "video", null, false) : key.Kind == Unknown ? new Source("(no source recorded)", key, null, null, false) : sources[key.Id];
            var cur = acc.TryGetValue(src.Id, out var a) ? a : (src, 0, 0, null);
            acc[src.Id] = (cur.Item1.Key.CompareTo(src.Key) <= 0 ? cur.Item1 : src, cur.Item2 + (sample ? 1 : 0), cur.Item3 + (ready ? 1 : 0), string.CompareOrdinal(pub ?? "", cur.Item4 ?? "") > 0 ? pub : cur.Item4);
        }
        return acc.Values.OrderBy(x => x.S.Key).Select(x => new Step(x.S, x.W, x.R, x.N)).ToList();
    }
}
