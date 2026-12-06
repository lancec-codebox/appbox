using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// The daily availability sweep (owner, 2026-11-14), on a yt-dlp node: no per-video polling. Every tracked video (a finished download) is mapped
/// once to its channel (from its info.json, remembered in channels/members.json); each channel is listed in full (an "ingest" channel also has a
/// watch job for its new uploads; the rest are "check" only) (flat, ~1 request per 100 videos); only a tracked video missing from its channel's
/// listing is checked on its own. Unavailable videos get videos/&lt;id&gt;/availability.json with yt-dlp's reason; a video that is back is restored.
/// The summary (availability.json) feeds the admin pages and the player's fallback. The job never ends: it is due again after <c>every</c> (1d).
/// </summary>
public sealed class AvailabilityStage(ITools tools, IStore store, Func<DateTimeOffset>? clock = null) : IStageHandler
{
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    public const string SweepId = "sweep";
    /// <summary>0.13.106: at most this many videos a run are mapped to their channel through info.json (inside download.zip, about 12 store ops each).</summary>
    public const int InfoFallback = 50;
    public static string MembersBlob(Paths p) => $"{p.Prefix}channels/members.json";
    public static string StateBlob(Paths p, string id) => $"{p.Prefix}videos/{id}/availability.json";
    public static string SummaryBlob(Paths p) => $"{p.Prefix}availability.json";
    /// <summary>0.13.103 (owner, 2026-11-29: "how many videos were added to the channels from the last sweep"): every channel's last full listing, {channel id: [video ids]}, gzipped JSON,
    /// one read and one write per sweep. A channel whose listing fails keeps its previous ids.</summary>
    public static string ListingsBlob(Paths p) => $"{p.Prefix}availability-listings.json.gz";

    public static JobDescriptor NewSweep(string every = "1d") => new() { Stage = "availability", JobId = SweepId, Kind = "sweep", Name = "availability sweep", Every = every, AddedAt = Protocol.NowUtc() };

    async Task<JsonObject?> J(string name, CancellationToken ct) => await store.GetAsync(name, ct) is { } b ? StoredJson.Parse(b.Data, name) as JsonObject : null;

    public async Task RunAsync(JobContext ctx)
    {
        var ct = ctx.Token; var paths = ctx.Paths; var job = ctx.Job; var at = Protocol.Utc(now());
        // 1. tracked videos: finished downloads
        var queue = ctx.Queue ?? throw new InvalidOperationException("availability runs on the queue");
        bool onWork = queue.Paths.IsWorkQueue;   // 0.13.26: on a downloader the sweep reads its input from a blob the download service wrote and hands back only "done"; it writes no queue
        var input = onWork && job.InputBlob != null ? await J(job.InputBlob, ct) : null;
        if (onWork && input == null) throw new InvalidOperationException("availability on the work queue needs its input blob");
        var ingested = input != null ? (input["ingest"] as JsonArray ?? []).Select(x => x!.ToString()).ToHashSet(StringComparer.Ordinal) : null;
        var tracked = input != null ? (input["tracked"] as JsonArray ?? []).Select(x => x!.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToList() : queue.Read(s => s.Subjects.Values.Where(x => x.Entries.TryGetValue("download", out var e) && e.State == "done").Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal).ToList());
        ctx.Report("availability", $"{tracked.Count} tracked videos");
        // 2. each video's channel, read once and remembered
        var members = await J(MembersBlob(paths), ct) ?? new JsonObject(); int learned = 0;
        // 0.13.106: the channel of each video from its video.json (youtube.channelId) through the aggregate, read once; info.json sits inside download.zip, where one read cost about
        // 12 store ops, and the first sweep of 2026-11-29 spent its 12,000-op budget on the first 1,000 of 5,500 videos. info.json stays the fallback for at most InfoFallback videos a run.
        var need = tracked.Where(id => members[id] == null).ToList(); int unmapped = 0;
        // 0.13.107: the download service maps the channels in region and hands them over in the input; the node reads the aggregate only when the input has no map
        if (need.Count > 0 && input?["channels"] is JsonObject handed && handed.Count > 0)
        {
            foreach (var id in need)
                if (handed[id] is JsonArray p && p.Count > 0 && p[0]?.ToString() is { Length: > 0 } hc) { members[id] = hc; members[id + "|name"] = p.Count > 1 ? p[1]?.ToString() : null; learned++; }
            need = need.Where(id => members[id] == null).ToList(); unmapped = need.Count; need.Clear();
            if (unmapped > 0) Log.Info($"availability: {unmapped} tracked videos have no channel in the service's map (the next sweep tries again)");
        }
        if (need.Count > 0)
        {
            var docs = await VideoJson.ReadManyAsync(store, paths, need, ct, all: true);
            int fallback = 0;
            foreach (var id in need)
            {
                var yt = docs.TryGetValue(id, out var d) ? d?.Root["youtube"] as JsonObject : null;
                if (yt?["channelId"]?.ToString() is { Length: > 0 } cid) { members[id] = cid; members[id + "|name"] = yt["channel"]?.ToString(); learned++; continue; }
                if (fallback++ < InfoFallback && await J(paths.Video(id, "info.json"), ct) is { } info && info["channel_id"]?.ToString() is { Length: > 0 } c2) { members[id] = c2; members[id + "|name"] = info["channel"]?.ToString(); learned++; continue; }
                unmapped++;
            }
            if (unmapped > 0) Log.Info($"availability: {unmapped} tracked videos have no channel yet (no youtube.channelId in video.json; the next sweep tries again)");
        }
        if (learned > 0) await store.PutAsync(MembersBlob(paths), Encoding(members), null, null, false, ct);
        var byChannel = tracked.Where(id => members[id] != null).GroupBy(id => members[id]!.ToString()).ToDictionary(g => g.Key, g => g.ToList());
        // 3. a channel is "ingest" when it has a watch job (its new uploads are classified and downloaded), else "check" only (owner, 2026-11-14):
        //    the sweep lists every channel of a tracked video either way, and never starts ingesting one by itself
        var channels = new JsonArray();
        // the previous sweep's summary is the state: which videos were unavailable and since when (one read, not a GET per upload; most uploads have no state blob)
        var goneSince = new Dictionary<string, string?>(StringComparer.Ordinal);
        var prevSummary = await J(SummaryBlob(paths), ct); var prevAt = prevSummary?["at"]?.ToString();
        foreach (var o in (prevSummary?["unavailable"] as JsonArray ?? []).OfType<JsonObject>().Where(o => o["id"] != null)) goneSince[o["id"]!.ToString()] = o["since"]?.ToString();
        // 4. one full listing per channel; only the missing are checked on their own
        var unavailable = new JsonArray(); var restoredIds = new JsonArray(); int checkedAlone = 0, restored = 0, gone = 0, listingsFailed = 0;
        // 0.13.103: the previous listings, to count what each channel added and dropped since the last sweep
        var prevListings = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (await store.GetAsync(ListingsBlob(paths), ct) is { } lb)
            foreach (var kv in (JsonNode.Parse(System.Text.Encoding.UTF8.GetString(Gunzip(lb.Data))) as JsonObject) ?? [])
                prevListings[kv.Key] = (kv.Value as JsonArray ?? []).Select(x => x!.ToString()).ToHashSet(StringComparer.Ordinal);
        var listings = new Dictionary<string, HashSet<string>>(prevListings, StringComparer.Ordinal); int added = 0, dropped = 0, compared = 0;
        foreach (var (cid, ids) in byChannel)
        {
            var r = await tools.RunYtDlpAsync(["--flat-playlist", "--no-warnings", "--print", "%(id)s", $"https://www.youtube.com/channel/{cid}/videos"], ct);
            var listed = r.ExitCode == 0 ? r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet() : [];
            if (r.ExitCode != 0) listingsFailed++;
            bool ingest = ingested != null ? ingested.Contains(cid) : queue.Read(s => s.Entry("ch-" + cid, "refresh") != null);
            int? chAdded = null, chDropped = null;
            if (r.ExitCode == 0)
            {
                if (prevListings.TryGetValue(cid, out var prev)) { chAdded = listed.Count(x => !prev.Contains(x)); chDropped = prev.Count(x => !listed.Contains(x)); added += chAdded.Value; dropped += chDropped.Value; compared++; }
                listings[cid] = listed;
            }
            channels.Add(new JsonObject { ["id"] = cid, ["name"] = members[ids[0] + "|name"]?.ToString(), ["mode"] = ingest ? "ingest" : "check", ["tracked"] = ids.Count, ["listed"] = r.ExitCode == 0 ? listed.Count : null, ["listingOk"] = r.ExitCode == 0, ["added"] = chAdded, ["dropped"] = chDropped });
            foreach (var id in ids)
            {
                bool wasGone = goneSince.ContainsKey(id);
                if (listed.Contains(id))
                {
                    if (wasGone) { await Put(StateBlob(paths, id), new JsonObject { ["available"] = true, ["checkedAt"] = at, ["since"] = at, ["evidence"] = "listed by its channel again" }, ct); restored++; restoredIds.Add(id); }
                    continue;
                }
                // missing from the listing (or the listing failed): ask about this one video
                checkedAlone++;
                var p = await tools.RunYtDlpAsync(["--no-warnings", "--skip-download", "--print", "%(availability)s", $"https://www.youtube.com/watch?v={id}"], ct);
                if (p.ExitCode == 0) { if (wasGone) { await Put(StateBlob(paths, id), new JsonObject { ["available"] = true, ["checkedAt"] = at, ["since"] = at, ["evidence"] = "plays again" }, ct); restored++; restoredIds.Add(id); } continue; }
                var reason = p.Stderr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ERROR", StringComparison.Ordinal)) ?? p.Stderr.Trim();
                reason = reason.Length > 300 ? reason[..300] : reason;
                var since = wasGone ? goneSince[id] ?? at : at;
                await Put(StateBlob(paths, id), new JsonObject { ["available"] = false, ["checkedAt"] = at, ["since"] = since, ["reason"] = reason, ["channel"] = cid }, ct);
                unavailable.Add(new JsonObject { ["id"] = id, ["channel"] = cid, ["since"] = since, ["reason"] = reason });
                if (!wasGone) gone++;
            }
        }
        var lj = new JsonObject(); foreach (var kv in listings.OrderBy(k => k.Key, StringComparer.Ordinal)) lj[kv.Key] = new JsonArray(kv.Value.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode)JsonValue.Create(x)).ToArray());
        await store.PutAsync(ListingsBlob(paths), Gzip(System.Text.Encoding.UTF8.GetBytes(lj.ToJsonString())), null, null, false, ct);
        await Put(SummaryBlob(paths), new JsonObject
        {
            ["v"] = 1, ["at"] = at, ["previousAt"] = prevAt, ["tracked"] = tracked.Count, ["mapped"] = byChannel.Sum(kv => kv.Value.Count), ["channels"] = byChannel.Count,
            ["listingsFailed"] = listingsFailed, ["checkedAlone"] = checkedAlone, ["newlyUnavailable"] = gone,
            ["channelsCompared"] = compared, ["videosAdded"] = added, ["videosDropped"] = dropped,   // 0.13.103: channel listings against the last sweep's
            ["unavailable"] = unavailable, ["restored"] = restoredIds, ["channelList"] = channels,
        }, ct);
        job.LastPolled = at; job.Attempts = 0; job.LastError = null;
        if (onWork) job.Result = new RunResult();
        ctx.NextDue = Protocol.Utc(now() + RefreshStage.ParseEvery(job.Every ?? "1d"));
        Log.Info($"availability: {tracked.Count} tracked, {byChannel.Count} channels ({listingsFailed} listings failed), {checkedAlone} checked alone: {gone} newly unavailable, {restored} back, {unavailable.Count} unavailable in all; "
            + (compared == 0 ? "no earlier listings to compare (the next sweep counts videos added and dropped)" : $"since {prevAt}: {added} videos added and {dropped} dropped across {compared} channels"));
    }

    static byte[] Encoding(JsonNode n) => JsonSerializer.SerializeToUtf8Bytes(n);
    static byte[] Gzip(byte[] b) { using var o = new MemoryStream(); using (var z = new System.IO.Compression.GZipStream(o, System.IO.Compression.CompressionLevel.Optimal)) z.Write(b); return o.ToArray(); }
    static byte[] Gunzip(byte[] b) { using var i = new System.IO.Compression.GZipStream(new MemoryStream(b), System.IO.Compression.CompressionMode.Decompress); using var o = new MemoryStream(); i.CopyTo(o); return o.ToArray(); }
    Task Put(string name, JsonNode n, CancellationToken ct) => store.PutAsync(name, Encoding(n), null, null, false, ct);
}
