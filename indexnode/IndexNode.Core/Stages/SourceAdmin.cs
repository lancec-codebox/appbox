namespace IndexNode;

/// <summary>
/// 0.13.124 the owner's hand on a source, from the phone (owner, 2026-12-01: "the ability for me to manage sources"; "mark the channel as trusted and restart downloading on that"):
/// the list of sources with what is waiting for each, and three changes: its priority, trusted, halt / resume (<see cref="SourceHalt"/>).
/// A source is its refresh entry in the full download queue; an upload belongs to it by the source its job records (or by the source's members, for uploads queued before jobs recorded one).
/// <para>Trusted (owner: "they should still go through the programmatic checks, just not the AI-requiring ones"): the source's uploads skip the AI classify. Still unclassified:
/// decided by the rules alone (unavailable, no length, shorter than <see cref="MinMinutes"/>), candidates go on to sample and download. Turned down by the AI before
/// ("classify: other ...", clip, recap, trailer, ...): opened again when the rules let them through. A new upload of a trusted source is decided the same way at the next top-up, before the classify node sees it.</para>
/// </summary>
public static class SourceAdmin
{
    public const int MinMinutes = 60;
    /// <summary>The kinds of rejection the rules themselves give: a trusted source's upload turned down for one of these stays turned down.</summary>
    static readonly string[] RuleKinds = ["short", "no length", "unavailable"];

    public sealed record Row(string Id, string? Kind, string? Name, string Url, int Priority, string? Schedule, bool Trusted, bool Halted, string? HaltReason, int? Members, string? LastListed, string? NextListing, int Waiting, int Ready, int HeldAi, int Unclassified, string? LastResult = null, bool ListingQueued = false, int? Walk = null, long? Subscribers = null, bool ListedFull = false, SortedDictionary<string, int>? Account = null, string? Thumb = null, string? Handle = null, string? Title = null, int UnknownLength = 0, int TooShort = 0, string? WaitingFrom = null, string? Verdict = null, string? VerdictReason = null);

    /// <summary>0.13.127: since 0.13.117 a listing's outcome is written to the source's row in the media table (lastFullAt, present, lastResult), not to the queue job, so the list takes it from there:
    /// one query of the <c>source</c> partition. Without it a source listed an hour ago still read "never listed" on the phone (2026-12-02, pl-PLGLAUWiHi0zo). Null table: the rows as they are.</summary>
    public static async Task<List<Row>> WithListingsAsync(List<Row> rows, IMediaTable? table, CancellationToken ct)
    {
        if (table == null) return rows;
        var t = (await table.QueryAsync($"PartitionKey eq '{SourceTable.SourcePartition}'", ["lastFullAt", "present", "listed", "lastResult"], ct)).ToDictionary(r => r.RowKey, StringComparer.Ordinal);
        return rows.Select(r => t.TryGetValue(r.Id, out var x) && !string.IsNullOrEmpty(x.Str("lastFullAt"))
            ? r with { LastListed = string.CompareOrdinal(x.Str("lastFullAt"), r.LastListed ?? "") > 0 ? x.Str("lastFullAt") : r.LastListed, Members = (int?)(x.Num("present") ?? x.Num("listed")) ?? r.Members, LastResult = x.Str("lastResult") } : r).ToList();
    }
    public sealed record TrustReport(bool Changed, int Decided, int Candidates, int Reopened, int StillRejected);

    public static string UrlOf(JobDescriptor? j, string id) => j?.Url is { Length: > 0 } u ? u : j?.Kind == "playlist" ? $"https://www.youtube.com/playlist?list={j.Id}" : $"https://www.youtube.com/channel/{j?.Id ?? (id.Length > 3 ? id[3..] : id)}";

    /// <summary>What the rules alone say about an upload: null lets it through, otherwise the kind and the reason of the rejection (the same words as the classify stage's).</summary>
    public static (string Kind, string Reason)? Rule(JobDescriptor d)
    {
        if (ClassifyJobs.IsUnavailable(d)) return ("unavailable", ClassifyJobs.UnavailableReason(d));
        if (d.Duration is null or <= 0) return ("no length", "no length in the listing");
        if (d.Duration is { } dur && dur < MinMinutes * 60) return ("short", $"{dur / 60:F0} min: shorter than {MinMinutes} min");
        return null;
    }

    /// <summary>The sources an upload came from: what any of its entries' jobs records (the download made after a sample check does not repeat it; the sample entry beside it does).</summary>
    static IEnumerable<string> SourcesOf(QSubject s) => s.Entries.Values.SelectMany(e => (e.Job?.Sources ?? []).Append(e.Job?.Source)).Where(x => x != null).Distinct()!;
    static bool Of(QSubject s, string sourceId, HashSet<string>? members) => (members?.Contains(s.Id) ?? false) || SourcesOf(s).Contains(sourceId);

    /// <summary>2026-12-15: the member lengths for the counts. A waiting sample queued before a listing gave its length records none, while the walk judges the member by its row; so the sources that have such a sample
    /// are looked up: in <paramref name="cached"/> (the service's member rows in memory) first and, with <paramref name="read"/>, from the table (one query each; the CLI does, the service's request does not). Null: nothing to look up.</summary>
    public static async Task<SourceAccount.MemberLengths?> LengthsAsync(JobQueue full, IMediaTable? table, Func<string, IReadOnlyCollection<SourceTable.Known>?>? cached, bool read, CancellationToken ct, string? only = null)
    {
        if (table == null) return null;
        var need = full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.Count == 1 && s.Entries.GetValueOrDefault("sample") is { State: "pending", Hold: null, Job.Duration: null or <= 0 }).SelectMany(SourcesOf).Where(x => only == null || x == only).Distinct().ToList());
        if (need.Count == 0) return null;
        var res = new Dictionary<string, IReadOnlyDictionary<string, double?>?>(StringComparer.Ordinal);
        foreach (var id in need)
        {
            var mem = cached?.Invoke(id) ?? (read ? (await SourceTable.ReadMembersAsync(table, id, ct)).Values : null); if (mem == null) continue;
            res[id] = mem.ToDictionary(k => k.Id, k => k.Duration, StringComparer.Ordinal);
        }
        return id => res.GetValueOrDefault(id);
    }

    /// <summary>Every source, highest priority first then by name, with what is waiting for it (counted from the jobs that record their source).</summary>
    public static List<Row> List(JobQueue full, SourceAccount.MemberLengths? lengths = null, Func<string, int, SourceCounts.Tally?>? noSubject = null) => full.Read(st =>
    {
        var memo = new Dictionary<string, IReadOnlyDictionary<string, double?>?>(StringComparer.Ordinal);
        var counts = new Dictionary<string, int[]>(StringComparer.Ordinal);   // waiting (sample the walk will take), ready (download), held as AI, unclassified, unknown length, too short
        // 0.13.135 a picture for the source's card (owner, 2026-12-02): the newest upload the queue records for it (YouTube shows a playlist by one of its videos too; a channel's own avatar is not known here)
        var newest = new Dictionary<string, (string Pub, string Id)>(StringComparer.Ordinal); var resident = new Dictionary<string, int>(StringComparer.Ordinal);   // resident uploads per source (the estimate of the members with no subject needs them)
        foreach (var s in st.Subjects.Values)
        {
            if (!s.Entries.ContainsKey("refresh") && noSubject != null) foreach (var src in SourcesOf(s)) resident[src] = resident.GetValueOrDefault(src) + 1;
            if (!s.Entries.ContainsKey("refresh") && s.Id.Length == 11 && (s.Pub ?? s.Entries.Values.Select(e => e.Job?.Pub).FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "") is { } pub)   // 0.13.136: an upload with no publish time still gives a picture (335 of 878 sources had one before)
                foreach (var src in SourcesOf(s)) { if (!newest.TryGetValue(src, out var nw) || string.CompareOrdinal(pub, nw.Pub) > 0) newest[src] = (pub, s.Id); }
            var open = s.Entries.Values.Where(e => !e.Final && e.Stage is "sample" or "download" or "check").ToList(); if (open.Count == 0) continue;
            int k = open.Any(e => e.State == Tags.Unclassified) ? 3 : open.Any(e => e.Hold == "ai") ? 2 : open.Any(e => e.Stage == "download") ? 1 : 0;   // one upload counts once
            // 2026-12-15: waiting is what the walk will take: a lone sample entry nobody holds or has claimed (TableWalk.State.Waiting), with a length of at least MinMinutes; the others are counted apart or left to the account (checking, duplicate, ...)
            QEntry? lone = null;
            if (k == 0 && (s.ClaimBy != null || s.Entries.Count != 1 || (lone = s.Entries.GetValueOrDefault("sample")) is not { State: "pending", Hold: null })) continue;
            foreach (var src in SourcesOf(s))
            {
                if (!counts.TryGetValue(src, out var c)) counts[src] = c = new int[6];
                c[k == 0 ? SourceAccount.WaitingPlace(SourceAccount.LengthFor(lengths, memo, src, s.Id, lone!)) switch { "unknownLength" => 4, "tooShort" => 5, _ => 0 } : k]++;
            }
        }
        // 0.13.129: the source's place in the walk (1 = first; halted sources have none), its subscribers and whether it was ever listed in full
        var place = SourceWalk.Sources(st, Protocol.NowUtc()).Values.OrderBy(x => x.Key).Select((x, i) => (x.Id, i)).ToDictionary(x => x.Id, x => x.i + 1, StringComparer.Ordinal);
        return st.Subjects.Values.Where(s => s.Entries.ContainsKey("refresh")).Select(s =>
        {
            var e = s.Entries["refresh"]; var j = e.Job; var c = (int[])(counts.GetValueOrDefault(s.Id)?.Clone() ?? new int[6]); string? from = null;
            if (noSubject?.Invoke(s.Id, resident.GetValueOrDefault(s.Id)) is { } ns) { c[0] += ns.Waiting; c[4] += ns.UnknownLength; c[5] += ns.TooShort; from = ns.At != null ? "last count " + ns.At : ns.Exact ? "members" : "member count"; }   // 2026-12-16: the members with no subject
            bool halted = e.State == "failed" && (e.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false);
            bool queued = e.State == "pending" && e.Priority == Protocol.RefreshNowPriority;   // a listing asked for by hand (or a new source's first look) that no node has taken yet
            return new Row(s.Id, j?.Kind, j?.Name, UrlOf(j, s.Id), j?.Priority ?? (queued ? 0 : e.Priority), j?.Schedule ?? j?.Every, j?.Trusted == true, halted, halted ? e.LastError : null, j?.Members, j?.LastRefresh ?? j?.LastLookup, j?.NextRefresh, c[0], c[1], c[2], c[3], null, queued, place.TryGetValue(s.Id, out var pl) ? pl : null, j?.Subscribers, j?.ListedFull != null, null, newest.TryGetValue(s.Id, out var th) ? th.Id : null, j?.Handle, j?.ChannelTitle, c[4], c[5], from, j?.Verdict, j?.VerdictReason);
        }).OrderByDescending(r => r.Priority).ThenBy(r => r.Name ?? r.Id, StringComparer.OrdinalIgnoreCase).ToList();
    });

    /// <summary>Sets or clears trusted on the source and, when it becomes or is trusted, decides its unclassified uploads by the rules and opens again the ones only the AI turned down.</summary>
    public static async Task<TrustReport> SetTrustedAsync(JobQueue full, string sourceId, bool trusted, IReadOnlyCollection<string>? members, bool dry, CancellationToken ct)
    {
        await full.PollAsync(ct); var at = full.NowUtc(); var mem = members?.ToHashSet(StringComparer.Ordinal);
        var src = full.Read(st => st.Entry(sourceId, "refresh")) ?? throw new ArgumentException($"no source {sourceId}");
        var lines = new List<QLine>(); bool changed = (src.Job?.Trusted == true) != trusted;
        if (changed) { var j = Sources.Clone(src.Job ?? new JobDescriptor { Stage = "refresh", JobId = sourceId }); j.Trusted = trusted ? true : null; lines.Add(new QLine { T = "upd", S = sourceId, Stage = "refresh", Job = j }); }
        int decided = 0, cand = 0, reopened = 0, still = 0;
        if (trusted)
            foreach (var (id, e) in full.Read(st => st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.ContainsKey("download") && Of(s, sourceId, mem)).Select(s => (s.Id, s.Entries["download"])).ToList()))
            {
                var d = Sources.Clone(e.Job ?? new JobDescriptor { Stage = "download", JobId = id }); d.Source ??= sourceId;
                if (e.State == Tags.Unclassified)
                {
                    var r = Rule(d); decided++; if (r == null) cand++;
                    lines.Add(ClassifyJobs.Decision(id, d, r == null, r?.Kind ?? "", r?.Reason ?? "", at));
                }
                else if (e.State == "failed" && e.Permanent == true && (e.LastError?.StartsWith("classify: ", StringComparison.Ordinal) ?? false))
                {
                    var why = e.LastError!["classify: ".Length..];
                    if (RuleKinds.Any(k => why.StartsWith(k, StringComparison.Ordinal)) || Rule(d) != null) { still++; continue; }   // a rule turned it down (or would): trusted does not change that
                    d.Reason = null; d.LastError = null; d.Permanent = null; d.FinishedAt = null; d.Classified = null; reopened++;
                    lines.Add(new QLine { T = "retry", S = id, Stage = "download", Due = at, At = at, Job = d });
                }
            }
        if (!dry) foreach (var chunk in JobQueue.Chunks(lines, _ => 600)) await full.AppendLinesAsync(chunk, ct);
        return new TrustReport(changed, decided, cand, reopened, still);
    }

    /// <summary>The trusted sources' unclassified uploads, decided by the rules before a classify batch is made (a new upload of a trusted source never reaches the AI). Returns how many were decided.</summary>
    public static async Task<int> DecideTrustedAsync(JobQueue full, CancellationToken ct)
    {
        var at = full.NowUtc();
        var lines = full.Read(st =>
        {
            var trusted = st.Subjects.Values.Where(s => s.Entries.TryGetValue("refresh", out var r) && r.Job != null && SourceVerdict.SkipsAi(r.Job)).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            if (trusted.Count == 0) return new List<QLine>();
            return st.Subjects.Values.Where(s => s.ClaimBy == null && s.Entries.TryGetValue("download", out var d) && d.State == Tags.Unclassified && ((d.Job?.Source is { } so && trusted.Contains(so)) || (d.Job?.Sources?.Any(trusted.Contains) ?? false)))
                .Select(s => { var d = Sources.Clone(s.Entries["download"].Job ?? new JobDescriptor { Stage = "download", JobId = s.Id }); var r = Rule(d); return ClassifyJobs.Decision(s.Id, d, r == null, r?.Kind ?? "", r?.Reason ?? "", at); }).ToList();
        });
        foreach (var chunk in JobQueue.Chunks(lines, _ => 600)) await full.AppendLinesAsync(chunk, ct);
        return lines.Count;
    }

    /// <summary>0.13.125 "Update members" (owner, 2026-12-01): the source's listing is due now, ahead of everything (<see cref="Protocol.RefreshNowPriority"/>); the next node that lists takes it
    /// (the phone's own run through Medusa, or a downloader), and the service folds what it saw into the member rows. False: a node is listing it right now. A halted source is refused.</summary>
    public static async Task<bool> ListNowAsync(JobQueue full, string sourceId, CancellationToken ct)
    {
        await full.PollAsync(ct);
        var e = full.Read(st => st.Entry(sourceId, "refresh")) ?? throw new ArgumentException($"no source {sourceId}");
        if (e.State == "failed" && (e.LastError?.StartsWith("source halted: ", StringComparison.Ordinal) ?? false)) throw new ArgumentException("the source is halted: resume it first");
        return await Sources.TriggerAsync(full, sourceId, "refresh", ct);
    }

    /// <summary>The source's priority, and the same on everything of it that is still waiting (sample, check and download entries alike). Returns how many uploads were re-tagged.</summary>
    public static async Task<int> SetPriorityAsync(JobQueue full, string sourceId, int priority, IReadOnlyCollection<string>? members, bool dry, CancellationToken ct)
    {
        Tags.CheckPriority(priority); await full.PollAsync(ct); var mem = members?.ToHashSet(StringComparer.Ordinal);
        var src = full.Read(st => st.Entry(sourceId, "refresh")) ?? throw new ArgumentException($"no source {sourceId}");
        var ids = full.Read(st => st.Subjects.Values.Where(s => s.Id != sourceId && Of(s, sourceId, mem) && s.Entries.Values.Any(e => !e.Final && e.Stage != "refresh" && e.Priority != priority)).Select(s => s.Id).ToList());
        // 0.13.129: the priority goes onto the source's job (an upd line): a pri line changes only entries still open, so a source whose listing was finished (schedule once) kept its old priority,
        // and a listing asked for by hand keeps its place at the front (its entry's 500 is left alone)
        var lines = new List<QLine>(); var sj = Sources.Clone(src.Job ?? new JobDescriptor { Stage = "refresh", JobId = sourceId }); sj.Priority = priority;
        bool asked = src.State == "pending" && src.Priority == Protocol.RefreshNowPriority;
        if (!asked && !src.Final) lines.Add(new QLine { T = "pri", S = sourceId, Pri = priority });
        lines.Add(new QLine { T = "upd", S = sourceId, Stage = "refresh", Job = sj });
        lines.AddRange(ids.Select(id => new QLine { T = "pri", S = id, Pri = priority }));
        if (!dry) foreach (var chunk in JobQueue.Chunks(lines, _ => 60)) await full.AppendLinesAsync(chunk, ct);
        return ids.Count;
    }

    /// <summary>0.13.151 (owner 2026-12-05: a source was not found in the app by its @handle or by the name YouTube shows): each channel's @handle and YouTube title from the uploads we hold a record of
    /// (video.json's youtube section; the channel's newest upload says it). No YouTube call. For <see cref="SetNamesAsync"/>.</summary>
    public static Dictionary<string, (string? Handle, string? Title)> NamesFromRecords(IEnumerable<System.Text.Json.Nodes.JsonObject> roots)
    {
        var best = new Dictionary<string, (string Date, string? Handle, string? Title)>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (root["youtube"] is not System.Text.Json.Nodes.JsonObject yt || yt["channelId"]?.ToString() is not { Length: > 0 } cid) continue;
            string date = yt["uploadDate"]?.ToString() ?? "";
            string? handle = (yt["info"] as System.Text.Json.Nodes.JsonObject)?["uploader_id"]?.ToString() is { Length: > 1 } h && h[0] == '@' ? h : null, title = yt["channel"]?.ToString() is { Length: > 0 } t ? t : null;
            if (handle == null && title == null) continue;
            if (!best.TryGetValue(cid, out var b)) { best[cid] = (date, handle, title); continue; }
            bool newer = string.CompareOrdinal(date, b.Date) > 0;
            best[cid] = (newer ? date : b.Date, newer ? handle ?? b.Handle : b.Handle ?? handle, newer ? title ?? b.Title : b.Title ?? title);
        }
        return best.ToDictionary(k => k.Key, k => (k.Value.Handle, k.Value.Title), StringComparer.Ordinal);
    }

    /// <summary>0.13.151: every channel source that has no @handle or no title gets the one <paramref name="byChannel"/> has for its channel id (an upd line each, 60 to an append); what a source has already is kept.
    /// Returns (channel sources, sources changed).</summary>
    public static async Task<(int Channels, int Changed)> SetNamesAsync(JobQueue full, IReadOnlyDictionary<string, (string? Handle, string? Title)> byChannel, bool dry, CancellationToken ct)
    {
        await full.PollAsync(ct); var lines = new List<QLine>(); int channels = 0;
        foreach (var (id, job) in full.Read(st => st.Subjects.Values.Where(s => s.Entries.TryGetValue("refresh", out var e) && e.Job is { Kind: "channel" }).Select(s => (s.Id, s.Entries["refresh"].Job!)).ToList()))
        {
            channels++;
            if (job.Id is not { Length: > 0 } cid || !byChannel.TryGetValue(cid, out var n)) continue;
            string? handle = job.Handle ?? n.Handle, title = job.ChannelTitle ?? n.Title;
            if (handle == job.Handle && title == job.ChannelTitle) continue;
            var upd = Sources.Clone(job); upd.Handle = handle; upd.ChannelTitle = title; lines.Add(new QLine { T = "upd", S = id, Stage = "refresh", Job = upd });
        }
        if (!dry) foreach (var chunk in JobQueue.Chunks(lines, _ => 60)) await full.AppendLinesAsync(chunk, ct);
        return (channels, lines.Count);
    }
}
