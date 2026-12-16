using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace IndexNode;

/// <summary>
/// 0.13.62: what a person's search page needs beyond POST /v1/search (owner, 2026-11-25: the phone app gets screenshot search and actor search; "it should find the representative frame and some
/// surrounding frames as well. For actor search it should show the shots and dramas the actor appears in"). Four routes of `indexnode serve`, all behind a bearer token (the serve token or the search token):
///   GET  /v1/frames?upload=&amp;at=&amp;around=2&amp;step=3&amp;width=320   the stored frame nearest the moment and the frames around it, as JPEGs, with the upload's title
///   POST /v1/actors/search (multipart "image", optional "upload") the faces of a picture, each with the actors it looks like (exact cosine against the actor index's unit centres); with "upload", also against that upload's own units
///   GET  /v1/actors/{actor}                                       the dramas and uploads an actor appears in
///   GET  /v1/actors/shots?upload=&amp;unit=&amp;count=6&amp;width=240     frames of one upload in which that actor's unit was seen, each with the face's box
/// 0.13.63, the owner's review of AI holds (the last one WRITES, and takes the serve token only):
///   GET  /v1/ai/holds                                             every upload held as AI in the two queues: score, verdict if any, title, channel, length
///   GET  /v1/ai/frames?upload=&amp;count=6&amp;width=240                 pictures of a held upload, from its sample (or its stored frames)
///   POST /v1/ai/verdict {"upload","verdict":"real"|"ai","reason","by"}   the owner's verdict, exactly what `indexnode ai set` does (AiHold.SetVerdictAsync): video.json gets ai.verdict, "real" releases the holds
/// Reads only. A ghosted frames.zip or cast.zip is made readable the usual way (the read commits its blocks); the actor index and the units files are never ghosted.
/// </summary>
/// <summary>The download service's queues are not loaded yet (a start in progress): the holds route answers 503 and the caller tries again.</summary>
public sealed class QueuesLoadingException() : Exception("the queues are still loading, try again");

public sealed class LookServer(IStore store, Paths paths, Tools tools, HttpClient http, SearchIndexCache index, int threads)
{
    public const int MaxAround = 6, MaxShots = 12, MaxFaces = 6, MaxWidth = 720;
    /// <summary>A face of the picture counts from this detector score; an actor is listed for a face from this cosine (the page says how close each one is; nothing is decided here).</summary>
    public const float MinFaceScore = 0.5f; public const double MinCosine = 0.40;
    readonly SemaphoreSlim faceGate = new(1, 1), actorsGate = new(1, 1);
    IFaceDetector? det; IFaceEmbedder? emb;
    ActorsIndex? actors; DateTimeOffset actorsChecked;
    /// <summary>0.13.146 (`--people-lookup` or config actors.people-lookup; off): the actor routes answer from the people index (index/people/). A face of the picture is embedded with w600k_r50 and compared with every person's vector (a scan); the actor of a hit is its identity, "P" and its number. Off: the actor index, as before.</summary>
    public bool People { get; set; }
    /// <summary>0.13.150 (`serve --capture-searches`): every actor search's picture and answer are kept (see <see cref="SearchCapture"/>). Null: nothing is kept.</summary>
    public SearchCapture? Capture { get; set; }
    /// <summary>0.13.164: the uploads excluded from search (see <see cref="SearchExclusions"/>): left out of the two actor answers. The serve shares one with the search route.</summary>
    public SearchExclusions Excluded { get; set; } = new();
    PeopleIndex? people; DateTimeOffset peopleChecked; IFaceEmbedder? emb50;
    /// <summary>Every unit's centre as floats, one row per unit, and the unit each row is: a face is compared with all of them exactly (about 25,000 rows of 512 today: a few milliseconds), so nothing depends on a shortlist.</summary>
    float[] centres = []; (int Upload, int Unit)[] centreOf = [];
    /// <summary>The whole vector file is kept in memory up to this size (120 MB at 2,400 uploads); past it a face is routed by bit code and re-checked by ranged reads, as the actors stage does.</summary>
    public static long MaxVecBytes = 1L << 30;
    long frameCalls, actorSearches, shotCalls;
    /// <summary>2026-12-16: the actor index (codes, vectors, the unit tables) and the people index (r50 vectors, identities), and the lookup's own centre table: exact for the arrays, an estimate for the unit tables.</summary>
    public IEnumerable<MemoryHolder> MemoryHolders()
    {
        var a = actors; var p = people; var c = centres;
        if (a != null)
        {
            yield return new MemoryHolder("actors-index.codes+vec+r50", MemoryReport.Bytes(a.Codes) + MemoryReport.Bytes(a.Vec) + MemoryReport.Bytes(a.R50Vec) + MemoryReport.Bytes(a.Mean), a.Count);
            yield return new MemoryHolder("actors-index.tables", a.Uploads.Sum(u => 120L + 120L * u.Units.Count) + 8L * a.RowUpload.Length, a.Uploads.Count, false);
        }
        yield return new MemoryHolder("actors-lookup.centres", MemoryReport.Bytes(c), centreOf.Length);
        if (p != null)
        {
            yield return new MemoryHolder("people-index.r50", MemoryReport.Bytes(p.Vec), p.Count);
            yield return new MemoryHolder("people-index.tables", p.Uploads.Sum(u => 120L + 80L * u.People.Count) + p.Reg.ById.Count * 300L, p.Uploads.Count, false);
        }
        yield return new MemoryHolder("lookup.titles", titles.Count * 160L, titles.Count, false);
        foreach (var h in HoldsHolder()) yield return h;
    }
    public JsonObject Counters() => new() { ["frames"] = Interlocked.Read(ref frameCalls), ["actorSearches"] = Interlocked.Read(ref actorSearches), ["shots"] = Interlocked.Read(ref shotCalls), ["actorIndex"] = actors?.Version, ["peopleIndex"] = people?.Version };

    static void CheckId(string id) { if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9_-]{6,40}$")) throw new ArgumentException("not a video id"); }

    /// <summary>The picture as a JPEG no wider than <paramref name="width"/> (a box downscale; never enlarged).</summary>
    public static byte[] Jpeg(Rgb im, int width, int quality = 80)
    {
        if (im.W > width) im = Thumbs.BoxResize(im, width, Math.Max(1, (int)Math.Round((double)im.H * width / im.W)));
        return Imaging.EncodeJpeg(im, quality);
    }

    /// <summary>Title, channel and length of an upload from the loaded search index's catalog (no store read); null fields when the catalog does not have it.</summary>
    async Task<JsonObject> InfoAsync(string upload, CancellationToken ct)
    {
        var cat = (await index.GetAsync(store, paths, ct))?.Catalog; var u = cat?.Find(upload); var (title, channel) = await TitleAsync(cat, upload, ct);
        return new JsonObject { ["upload"] = upload, ["title"] = title, ["channel"] = channel, ["duration"] = u?.DurationSeconds, ["group"] = u?.GroupId, ["url"] = "https://www.youtube.com/watch?v=" + upload };
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string? Title, string? Channel)> titles = new(StringComparer.Ordinal);
    /// <summary>Title and channel: the catalog's, and for an upload whose catalog entry has none (about a third on 2026-11-25: uploads from before video.json carried them) its stored YouTube info (info.json inside download.zip), read once and remembered.</summary>
    async Task<(string? Title, string? Channel)> TitleAsync(Catalog? cat, string upload, CancellationToken ct)
    {
        var u = cat?.Find(upload); if (!string.IsNullOrEmpty(u?.Title)) return (u!.Title, u.Channel);
        if (titles.TryGetValue(upload, out var t)) return t;
        try
        {
            if (await store.GetAsync(paths.Video(upload, "info.json"), ct) is { } b && JsonNode.Parse(Encoding.UTF8.GetString(b.Data)) is JsonObject o)
                t = (o["title"] is JsonValue tv && tv.TryGetValue<string>(out var ts) ? ts : null, o["channel"] is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : o["uploader"] is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : null);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or FileNotFoundException) { }
        return titles[upload] = t;
    }

    // ---- frames around a moment

    public async Task<JsonObject> FramesAsync(string upload, double at, int around, double step, int width, CancellationToken ct)
    {
        CheckId(upload); around = Math.Clamp(around, 0, MaxAround); step = Math.Clamp(step, 1, 600); width = Math.Clamp(width, 64, MaxWidth);
        await using var src = await SheetCommand.FramesSource.OpenAsync(store, paths, upload, tools, ct) ?? throw new FileNotFoundException($"{upload} has no stored frames");
        var got = new SortedDictionary<double, (SheetCommand.Shot Shot, bool Hit)>();
        // the moment itself first, so a neighbour that lands on the same stored frame never replaces it
        foreach (int k in Enumerable.Range(0, 2 * around + 1).Select(i => i == 0 ? 0 : (i + 1) / 2 * (i % 2 == 1 ? -1 : 1)))
        {
            double want = at + k * step; if (want < 0 || (k > 0 && src.Duration > 0 && want > src.Duration + step)) continue;
            if (await src.AtAsync(want, ct) is { } s && !got.ContainsKey(s.T)) got[s.T] = (s, k == 0);
        }
        Interlocked.Increment(ref frameCalls);
        return new JsonObject
        {
            ["info"] = await InfoAsync(upload, ct), ["at"] = Math.Round(at, 2),
            ["frames"] = new JsonArray(got.Values.Select(x => (JsonNode?)new JsonObject { ["t"] = Math.Round(x.Shot.T, 2), ["timestamp"] = SheetCommand.Clock(x.Shot.T), ["hit"] = x.Hit, ["jpeg"] = Convert.ToBase64String(Jpeg(x.Shot.Im, width)) }).ToArray()),
        };
    }

    // ---- actors

    /// <summary>The actor index, loaded on the first call and looked at again (head.json, one read) at most every ten minutes, on a request: no timer.</summary>
    async Task<(ActorsIndex Idx, ActorsIO Io)> ActorsAsync(CancellationToken ct)
    {
        var io = new ActorsIO(store, paths, dry: true);
        await actorsGate.WaitAsync(ct);
        try
        {
            if (actors != null && DateTimeOffset.UtcNow - actorsChecked < TimeSpan.FromMinutes(10)) return (actors, io);
            var head = await io.GetAsync(ActorsData.HeadFile(paths), ct) ?? throw new FileNotFoundException("there is no actor index yet");
            int v = (int?)(JsonNode.Parse(Encoding.UTF8.GetString(head.Data)) as JsonObject)?["version"] ?? 0;
            if (actors == null || actors.Version != v)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                actors = (await ActorsIndex.LoadAsync(io, ct, withVec: true, head: head, vecCap: MaxVecBytes, links: false)).Idx ?? throw new InvalidOperationException("the actor index could not be read");
                centres = []; centreOf = [];
                if (actors.Vec is { } vec)
                {
                    centreOf = actors.Uploads.SelectMany((u, i) => u.Units.Select((_, k) => (i, k))).ToArray(); centres = new float[(long)centreOf.Length * actors.Dim];
                    for (int r = 0; r < centreOf.Length; r++) { int row = actors.Uploads[centreOf[r].Upload].Units[centreOf[r].Unit].Row; for (int d = 0; d < actors.Dim; d++) centres[r * actors.Dim + d] = (float)BitConverter.ToHalf(vec, (row * actors.Dim + d) * 2); }
                }
                Log.Info($"serve: actor index v{actors.Version} loaded ({actors.Uploads.Count} uploads, {actors.Count} vectors, {(actors.Vec == null ? "vectors by range" : "vectors in memory")}) in {sw.Elapsed.TotalSeconds:0.0}s");
            }
            actorsChecked = DateTimeOffset.UtcNow; return (actors, io);
        }
        finally { actorsGate.Release(); }
    }

    /// <summary>The people index, loaded on the first call and looked at again (head.json, one read) at most every ten minutes, on a request: no timer.</summary>
    async Task<PeopleIndex> PeopleAsync(CancellationToken ct)
    {
        var io = new ActorsIO(store, paths, dry: true);
        await actorsGate.WaitAsync(ct);
        try
        {
            if (people != null && DateTimeOffset.UtcNow - peopleChecked < TimeSpan.FromMinutes(10)) return people;
            var head = await io.GetAsync(PeopleIndex.HeadFile(paths), ct) ?? throw new FileNotFoundException("there is no people index yet");
            int v = (int?)(JsonNode.Parse(Encoding.UTF8.GetString(head.Data)) as JsonObject)?["version"] ?? 0;
            if (people == null || people.Version != v)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                people = (await PeopleIndex.LoadAsync(io, ct, vec: true, anchors: false)).Idx ?? throw new InvalidOperationException("the people index could not be read");
                Log.Info($"serve: people index v{people.Version} loaded ({people.Uploads.Count} uploads, {people.Count} people) in {sw.Elapsed.TotalSeconds:0.0}s");
            }
            peopleChecked = DateTimeOffset.UtcNow; return people;
        }
        finally { actorsGate.Release(); }
    }

    /// <summary>The aligned faces as w600k_r50 vectors of length 1 (what the people index holds).</summary>
    async Task<List<float[]>> R50Async(List<Rgb> aligned, CancellationToken ct)
    {
        if (aligned.Count == 0) return [];
        await faceGate.WaitAsync(ct);
        try { emb50 ??= new ArcFace(await CastReembed.ModelPathAsync("w600k_r50", http, ct), Math.Max(1, threads)); return emb50.EmbedBatch(aligned).Select(v => PeoplePass.Unit(v)).ToList(); }
        finally { faceGate.Release(); }
    }
    /// <summary>For tests: the r50 embedder (the real one is 166 MB).</summary>
    public IFaceEmbedder? R50ForTests { set => emb50 = value; }
    /// <summary>For tests: the detector and the cast embedder (the real ones are downloaded).</summary>
    public (IFaceDetector Det, IFaceEmbedder Emb) FaceModelsForTests { set { det = value.Det; emb = value.Emb; } }

    /// <summary>0.13.149 (owner 2026-12-05: the first actor search after a start took 42 s on the service): everything the first actor search of the people lookup would otherwise load while its caller waits:
    /// the people index, the detector and the cast embedder, and w600k_r50 (downloaded when the box does not have it, then run once on a blank face). `serve` starts it in the background once the search index
    /// is warm; a search that arrives before it is done waits for the same loads, as before. Returns what it did; nothing with the people lookup off.</summary>
    public async Task<string> WarmPeopleAsync(CancellationToken ct)
    {
        if (!People) return "the people lookup is off: nothing to load";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var px = await PeopleAsync(ct); double indexS = sw.Elapsed.TotalSeconds;
        await faceGate.WaitAsync(ct);
        try { await FaceModelsAsync(ct); } finally { faceGate.Release(); }
        var blank = new byte[112 * 112 * 3]; Array.Fill(blank, (byte)128);
        await R50Async([new Rgb(blank, 112, 112)], ct);
        return $"people index v{px.Version} ({px.Uploads.Count} uploads, {px.Count} people) in {indexS:0.0}s; face models and w600k_r50 loaded, all in {sw.Elapsed.TotalSeconds:0.0}s";
    }
    /// <summary>The detector and the cast embedder, loaded once (the caller holds faceGate).</summary>
    async Task FaceModelsAsync(CancellationToken ct)
    {
        if (det == null || emb == null) { var (d, r) = await Models.EnsureBuffaloSAsync(http, ct); det = new Scrfd(d, Math.Max(1, threads)); emb = new ArcFace(r, Math.Max(1, threads)); }
    }
    static string? PersonActor(PeopleIndex px, string upload, string unit) => px.Uploads.FirstOrDefault(u => u.Id == upload).People?.FirstOrDefault(p => p.Key == unit) is { } p ? PeopleIndex.Label(p.Who) : null;
    /// <summary>Every person of the index that has the identity: (upload, person key, faces, production).</summary>
    static List<(string Upload, string Unit, int N, string Prod)> Appearances(PeopleIndex px, int who) => px.Uploads.SelectMany(u => u.People.Where(p => p.Who == who).Select(p => (u.Id, p.Key, p.N, u.Prod))).ToList();

    async Task<JsonObject> PeopleSearchAsync(Rgb im, List<(FaceDet Det, float[] Vec, Rgb Aligned)> faces, int top, double faceMs, System.Diagnostics.Stopwatch sw, string? upload, CancellationToken ct)
    {
        var px = await PeopleAsync(ct); var v50 = await R50Async(faces.Select(f => f.Aligned).ToList(), ct); double r50Ms = sw.Elapsed.TotalMilliseconds - faceMs;
        bool Gone(string u) => Excluded.Contains(u);   // 0.13.164
        UnitDoc? own = null;
        if (!string.IsNullOrEmpty(upload)) { CheckId(upload); if (await store.GetAsync(ActorsData.UnitFile(paths, upload), ct) is { } ub) own = UnitDoc.FromBytes(ub.Data, ActorsData.UnitFile(paths, upload)); }
        var outFaces = new JsonArray();
        for (int i = 0; i < faces.Count; i++)
        {
            var (d, v, al) = faces[i];
            // one line per identity: its closest person; how many dramas and uploads it is in comes from the whole index
            var best = px.Scan(v50[i], MinCosine, 400, Math.Max(1, threads)).Where(h => !Gone(px.Uploads[h.Upload].Id)).GroupBy(h => px.Uploads[h.Upload].People[h.Person].Who).Select(g => g.First()).Take(top).ToList();
            var list = new JsonArray();
            foreach (var (u, k, cos) in best)
            {
                var p = px.Uploads[u].People[k]; var where = Appearances(px, p.Who).Where(x => !Gone(x.Upload)).ToList();
                list.Add(new JsonObject { ["actor"] = PeopleIndex.Label(p.Who), ["name"] = px.Reg.ById.TryGetValue(p.Who, out var idn) && idn.Name.Length > 0 ? idn.Name : null, ["cosine"] = Math.Round(cos, 4), ["dramas"] = where.Select(x => x.Prod).Distinct(StringComparer.Ordinal).Count(), ["uploads"] = where.Count, ["upload"] = px.Uploads[u].Id, ["unit"] = p.Key });
            }
            outFaces.Add(new JsonObject
            {
                ["box"] = new JsonArray(Rel(d.X, im.W), Rel(d.Y, im.H), Rel(d.W, im.W), Rel(d.H, im.H)), ["score"] = Math.Round(d.Score, 3),
                ["jpeg"] = Convert.ToBase64String(Imaging.EncodeJpeg(al, 85)), ["actors"] = list, ["inUpload"] = own == null ? null : OwnUnits(own, v, x => PersonActor(px, own.Id, x.Key)),
            });
        }
        Interlocked.Increment(ref actorSearches);
        return new JsonObject { ["actorIndex"] = px.Version, ["people"] = true, ["image"] = new JsonObject { ["width"] = im.W, ["height"] = im.H }, ["faces"] = outFaces, ["timings"] = new JsonObject { ["faceMs"] = Math.Round(faceMs, 1), ["r50Ms"] = Math.Round(r50Ms, 1), ["totalMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1) } };
    }

    async Task<Rgb> DecodeAsync(byte[] image, CancellationToken ct)
    {
        try
        {
            if (InProcessMedia.IsWebp(image)) image = await InProcessMedia.WebpToPngAsync(await tools.FfmpegAsync(ct), image, ct);
            return InProcessMedia.DecodeImage(image);
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { throw new ArgumentException("the image could not be read: " + e.Message); }
    }

    /// <summary>The faces of the picture (largest first, at most <see cref="MaxFaces"/>), each embedded with the cast step's own models (det_500m + w600k_mbf, what the index's unit centres were made with).</summary>
    async Task<List<(FaceDet Det, float[] Vec, Rgb Aligned)>> FacesAsync(Rgb im, CancellationToken ct)
    {
        await faceGate.WaitAsync(ct);
        try
        {
            await FaceModelsAsync(ct);
            var dets = det!.Detect(im).Where(x => x.Score >= MinFaceScore).OrderByDescending(x => x.W * x.H).Take(MaxFaces).ToList();
            if (dets.Count == 0) return [];
            var aligned = dets.Select(x => Imaging.AlignFace(im, x.Kps)).ToList(); var vecs = emb!.EmbedBatch(aligned);
            foreach (var v in vecs) FaceMath.L2(v);
            return dets.Select((x, i) => (x, vecs[i], aligned[i])).ToList();
        }
        finally { faceGate.Release(); }
    }

    /// <summary>The units nearest a face, best first: exact against every unit centre when the vectors are in memory, otherwise the bit-code shortlist re-checked by ranged reads.</summary>
    async Task<List<(int Upload, int Unit, double Cos)>> NearestAsync(ActorsIndex idx, ActorsIO io, float[] v, int keep, CancellationToken ct)
    {
        if (centres.Length > 0)
        {
            int dim = idx.Dim; var cos = new double[centreOf.Length];
            Parallel.For(0, centreOf.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) }, r => { double s = 0; int o = r * dim; for (int d = 0; d < dim; d++) s += centres[o + d] * v[d]; cos[r] = s; });
            return Enumerable.Range(0, cos.Length).OrderByDescending(r => cos[r]).Take(keep).Select(r => (centreOf[r].Upload, centreOf[r].Unit, cos[r])).ToList();
        }
        var routed = idx.Route(v, Math.Max(keep, 400), _ => true);
        await idx.PrefetchAsync(io, routed.Select(x => idx.Uploads[x.Upload].Units[x.Unit].Row), ct);
        return (await idx.ExactAsync(io, v, routed, ct)).Take(keep).ToList();
    }

    public async Task<JsonObject> ActorsSearchAsync(byte[] image, int top, CancellationToken ct, string? upload = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); top = Math.Clamp(top, 1, 20);
        var im = await DecodeAsync(image, ct);
        var faces = await FacesAsync(im, ct); double faceMs = sw.Elapsed.TotalMilliseconds;
        if (People) return await PeopleSearchAsync(im, faces, top, faceMs, sw, upload, ct);
        var (idx, io) = await ActorsAsync(ct);
        bool Gone(string u) => Excluded.Contains(u);   // 0.13.164
        // the drama is already known (a scene search found it): the face is also compared with that upload's own units, straight from its units file
        UnitDoc? own = null;
        if (!string.IsNullOrEmpty(upload)) { CheckId(upload); if (await store.GetAsync(ActorsData.UnitFile(paths, upload), ct) is { } ub) own = UnitDoc.FromBytes(ub.Data, ActorsData.UnitFile(paths, upload)); }
        var outFaces = new JsonArray();
        foreach (var (d, v, al) in faces)
        {
            var exact = (await NearestAsync(idx, io, v, 200, ct)).Where(x => !Gone(idx.Uploads[x.Upload].Id)).ToList();   // 0.13.164: before the top cut
            // one line per actor: its closest unit; how many dramas and uploads it is in comes from the whole index
            var best = exact.Where(x => x.Cos >= MinCosine).GroupBy(x => idx.Uploads[x.Upload].Units[x.Unit].Actor, StringComparer.Ordinal).Select(g => g.First()).Take(top).ToList();
            var list = new JsonArray();
            foreach (var (u, k, cos) in best)
            {
                var unit = idx.Uploads[u].Units[k]; var where = Appearances(idx, unit.Actor).Where(x => !Gone(x.Upload)).ToList();
                list.Add(new JsonObject { ["actor"] = unit.Actor, ["cosine"] = Math.Round(cos, 4), ["dramas"] = where.Select(x => x.Prod).Distinct(StringComparer.Ordinal).Count(), ["uploads"] = where.Count, ["upload"] = idx.Uploads[u].Id, ["unit"] = unit.Key });
            }
            outFaces.Add(new JsonObject
            {
                ["box"] = new JsonArray(Rel(d.X, im.W), Rel(d.Y, im.H), Rel(d.W, im.W), Rel(d.H, im.H)), ["score"] = Math.Round(d.Score, 3),
                ["jpeg"] = Convert.ToBase64String(Imaging.EncodeJpeg(al, 85)), ["actors"] = list, ["inUpload"] = own == null ? null : OwnUnits(own, v, x => ActorOf(idx, own.Id, x.Key) ?? x.Actor),
            });
        }
        Interlocked.Increment(ref actorSearches);
        return new JsonObject { ["actorIndex"] = idx.Version, ["image"] = new JsonObject { ["width"] = im.W, ["height"] = im.H }, ["faces"] = outFaces, ["timings"] = new JsonObject { ["faceMs"] = Math.Round(faceMs, 1), ["totalMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1) } };
    }
    /// <summary>The upload's own units nearest the face (centre cosine, and the best of the unit's representative faces), best three.</summary>
    static JsonArray OwnUnits(UnitDoc doc, float[] v, Func<UnitRec, string?> actor) => new(doc.Units.Where(u => u.Vec.Length > 0 && u.Vec[0].Length == v.Length)
        .Select(u => (U: u, Cos: CastLogic.Cosine(v, u.Vec[0]), Best: u.Vec.Max(r => CastLogic.Cosine(v, r)))).OrderByDescending(x => x.Cos).Take(3)
        .Select(x => (JsonNode?)new JsonObject { ["upload"] = doc.Id, ["unit"] = x.U.Key, ["actor"] = actor(x.U), ["cosine"] = Math.Round(x.Cos, 4), ["best"] = Math.Round(x.Best, 4), ["faces"] = x.U.N }).ToArray());
    /// <summary>The actor a unit belongs to, as the index has it (a units file written before the index build carries no actor id).</summary>
    static string? ActorOf(ActorsIndex idx, string upload, string unit) => idx.Uploads.FirstOrDefault(u => u.Id == upload).Units?.FirstOrDefault(x => x.Key == unit)?.Actor is { Length: > 0 } a ? a : null;
    static JsonNode Rel(float v, int of) => JsonValue.Create(Math.Round(Math.Clamp(v / Math.Max(1, of), 0, 1), 4));

    /// <summary>Every unit of the index that belongs to the actor: (upload, unit key, faces, production).</summary>
    static List<(string Upload, string Unit, int N, string Prod)> Appearances(ActorsIndex idx, string actor) =>
        idx.Uploads.SelectMany(u => u.Units.Where(x => x.Actor == actor).Select(x => (u.Id, x.Key, x.N, x.Prod))).ToList();

    public async Task<JsonObject> ActorAsync(string actor, CancellationToken ct)
    {
        if (actor.Length is 0 or > 64) throw new ArgumentException("not an actor id");
        List<(string Upload, string Unit, int N, string Prod)> where; int version; string? name = null;
        if (People)
        {
            if (!PeopleIndex.TryLabel(actor, out var num)) throw new ArgumentException("not an actor of the people index (P and a number)");
            var px = await PeopleAsync(ct); int who = px.Reg.Resolve(num); where = Appearances(px, who); version = px.Version;   // a merged number leads to the identity it was merged into
            if (where.Count == 0) throw new FileNotFoundException($"the people index (v{px.Version}) has no actor {actor}");
            actor = PeopleIndex.Label(who); name = px.Reg.ById.TryGetValue(who, out var idn) && idn.Name.Length > 0 ? idn.Name : null;
        }
        else
        {
            var (idx, _) = await ActorsAsync(ct); where = Appearances(idx, actor); version = idx.Version;
            if (where.Count == 0) throw new FileNotFoundException($"the actor index (v{idx.Version}) has no actor {actor}");
        }
        var cat = (await index.GetAsync(store, paths, ct))?.Catalog;
        where = where.Where(x => !Excluded.Contains(x.Upload)).ToList();   // 0.13.164: excluded uploads leave the actor's dramas, rows and counts

        // a drama = a production of the index; inside it the uploads the actor was seen in, the one with most faces first
        var dramas = where.GroupBy(x => x.Prod.Length > 0 ? x.Prod : x.Upload, StringComparer.Ordinal).Select(g => (Prod: g.Key, Ups: g.GroupBy(x => x.Upload, StringComparer.Ordinal).Select(ug => ug.OrderByDescending(x => x.N).First()).OrderByDescending(x => x.N).ToList()))
            .OrderByDescending(d => d.Ups.Sum(x => x.N)).ToList();
        var names = new Dictionary<string, (string? Title, string? Channel)>(StringComparer.Ordinal);
        foreach (var x in dramas.SelectMany(d => d.Ups)) names[x.Upload] = await TitleAsync(cat, x.Upload, ct);
        return new JsonObject
        {
            ["actor"] = actor, ["name"] = name, ["actorIndex"] = version,
            ["dramas"] = new JsonArray(dramas.Select(d => (JsonNode?)new JsonObject
            {
                ["drama"] = d.Prod, ["title"] = names[d.Ups[0].Upload].Title, ["faces"] = d.Ups.Sum(x => x.N),
                ["uploads"] = new JsonArray(d.Ups.Select(x => (JsonNode?)new JsonObject { ["upload"] = x.Upload, ["unit"] = x.Unit, ["faces"] = x.N, ["title"] = names[x.Upload].Title, ["channel"] = names[x.Upload].Channel, ["duration"] = cat?.Find(x.Upload)?.DurationSeconds, ["url"] = "https://www.youtube.com/watch?v=" + x.Upload }).ToArray()),
            }).ToArray()),
        };
    }

    /// <summary>Frames of one upload in which the unit's faces were found, spread over the stretch it appears in. The face times come from the upload's stored faces (cast/faces.json), the unit's face list from its units file.</summary>
    public async Task<JsonObject> ShotsAsync(string upload, string unitKey, int count, int width, CancellationToken ct)
    {
        CheckId(upload); count = Math.Clamp(count, 1, MaxShots); width = Math.Clamp(width, 64, MaxWidth);
        var ub = await store.GetAsync(ActorsData.UnitFile(paths, upload), ct) ?? throw new FileNotFoundException($"{upload} has no units file");
        var unit = UnitDoc.FromBytes(ub.Data, ActorsData.UnitFile(paths, upload)).Units.FirstOrDefault(x => x.Key == unitKey) ?? throw new FileNotFoundException($"{upload} has no unit {unitKey}");
        var fj = await store.GetAsync(paths.Video(upload, "cast/faces.json"), ct) ?? throw new FileNotFoundException($"{upload} has no stored faces");
        var all = (JsonNode.Parse(Encoding.UTF8.GetString(fj.Data)) as JsonObject)?["faces"] as JsonArray ?? [];
        var mine = unit.Faces.Where(i => i >= 0 && i < all.Count).Select(i => all[i] as JsonObject).Where(f => f?["t"] != null && f["box"] is JsonArray { Count: 4 })
            .Select(f => (T: f!["t"]!.GetValue<double>(), Box: (f["box"] as JsonArray)!.Select(v => v!.GetValue<float>()).ToArray())).OrderBy(f => f.T).ToList();
        // one face per frame time, then `count` of them evenly through the list (first and last included)
        mine = mine.GroupBy(f => f.T).Select(g => g.OrderByDescending(f => f.Box[2] * f.Box[3]).First()).ToList();
        var pick = mine.Count <= count ? mine : Enumerable.Range(0, count).Select(i => mine[(int)Math.Round(i * (mine.Count - 1.0) / (count - 1.0))]).Distinct().ToList();
        var shots = new JsonArray();
        if (pick.Count > 0)
        {
            await using var src = await SheetCommand.FramesSource.OpenAsync(store, paths, upload, tools, ct) ?? throw new FileNotFoundException($"{upload} has no stored frames");
            foreach (var f in pick)
            {
                if (await src.AtAsync(f.T, ct) is not { } s || Math.Abs(s.T - f.T) > 1.5) continue;   // the frame the face was found on, not a neighbour
                shots.Add(new JsonObject { ["t"] = Math.Round(s.T, 2), ["timestamp"] = SheetCommand.Clock(s.T), ["box"] = new JsonArray(Rel(f.Box[0], s.Im.W), Rel(f.Box[1], s.Im.H), Rel(f.Box[2], s.Im.W), Rel(f.Box[3], s.Im.H)), ["jpeg"] = Convert.ToBase64String(Jpeg(s.Im, width)) });
            }
        }
        Interlocked.Increment(ref shotCalls);
        return new JsonObject { ["info"] = await InfoAsync(upload, ct), ["unit"] = unitKey, ["actor"] = People ? (people is { } px ? PersonActor(px, upload, unitKey) : null) : actors is { } ai ? ActorOf(ai, upload, unitKey) ?? unit.Actor : unit.Actor, ["faces"] = unit.N, ["first"] = Math.Round(unit.First, 2), ["last"] = Math.Round(unit.Last, 2), ["shots"] = shots };
    }

    // ---- AI holds (0.13.63)

    readonly SemaphoreSlim queueGate = new(1, 1);
    JobQueue? procQ, dlQ;
    /// <summary>The processing queue and the full download queue, opened on the first call as the CLI opens them (`ai set`); tests hand in their own.</summary>
    public Func<CancellationToken, Task<(JobQueue Processing, JobQueue Download)>>? Queues { get; set; }
    /// <summary>2026-12-16: set by the download service host: the service's processing and full queues once it has loaded them (null before, or when this serve does not hold the service lease): the holds list then reads those instances and opens none of its own. Null property (shadow, no service): QueuesAsync opens its own.</summary>
    public Func<(JobQueue Processing, JobQueue Download)?>? SharedQueues { get; set; }
    /// <summary>How long a request waits for the service's queues to load (polling every <see cref="QueuesPoll"/>) before it is answered 503 "the queues are still loading". Settable for tests.</summary>
    public TimeSpan QueuesWait { get; set; } = TimeSpan.FromMinutes(3); public TimeSpan QueuesPoll { get; set; } = TimeSpan.FromMilliseconds(500);
    /// <summary>Builds the holds cache once, now (serve start, after the service's queues are loaded), and logs the build time. A fault is logged; the first request then builds it as before.</summary>
    public async Task WarmHoldsAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { var r = await HoldsAsync(ct); Log.Info($"serve: ai holds cache warm: {(int?)r["count"]} holds, read {(int?)r["read"]}, {sw.Elapsed.TotalSeconds:0.0}s"); }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Info("serve: ai holds cache not warmed (" + Redact.Sas(e.Message) + "); the first request builds it"); }
    }
    async Task<(JobQueue Processing, JobQueue Download)> QueuesAsync(CancellationToken ct)
    {
        if (Queues != null) return await Queues(ct);
        if (SharedQueues is { } sharedOf)
        {
            // this serve hosts the download service: its queues are the only ones (a second ~1.5 GB copy is never opened); right after a start they are still loading, so wait for them
            var deadline = DateTime.UtcNow + QueuesWait;
            (JobQueue Processing, JobQueue Download)? got;
            while ((got = sharedOf()) is null)
            {
                if (DateTime.UtcNow >= deadline) throw new QueuesLoadingException();
                await Task.Delay(QueuesPoll, ct);
            }
            var shared = got.Value;
            procQ = null; dlQ = null;   // an own copy opened before the service was there is dropped, so it can be collected
            return shared;
        }
        await queueGate.WaitAsync(ct);
        try
        {
            if (procQ == null || dlQ == null)
            {
                await JobQueue.RequireSnapshotAsync(store, paths, ct);
                var po = JobQueue.OpenAsync(store, paths, "serve-look", false, ct); var d0 = JobQueue.OpenAsync(store, paths, "serve-look", true, ct);   // the two opens overlap (each reads its own snapshot)
                await Task.WhenAll(po, d0); procQ = po.Result; dlQ = d0.Result;
            }
            return (procQ, dlQ);
        }
        finally { queueGate.Release(); }
    }

    // 2026-12-16 (owner: "why does the review tab take so long to load?"): the list is kept in memory. The first request reads the records of every held upload ($select: only what the list shows, queries of 40 ids, 8 at a time);
    // later requests read only the uploads whose queue entries are new since (an id is read when the cache does not hold it; no timestamp decides), a verdict updates its row in place, and a hold that left the queues drops out.
    // No timer and no periodic read: the cache is only touched inside a request.
    public const int HoldsChunk = 40, HoldsParallel = 8;
    /// <summary>A row with no title (its record had none yet when read) is read again after this long, inside a request that finds it.</summary>
    public static TimeSpan HoldsRetryUntitled { get; set; } = TimeSpan.FromMinutes(5);
    sealed class HoldRow { public string Id = ""; public double? Score; public string? Verdict, VerdictAt, VerdictBy, Title, Channel; public double? Duration; public string AddedSeen = ""; public DateTimeOffset ReadAt; }
    readonly Dictionary<string, HoldRow> holdRows = new(StringComparer.Ordinal);
    readonly SemaphoreSlim holdsGate = new(1, 1);
    DateTimeOffset holdsCachedAt; long holdsBuiltMs, holdsBuilds, holdsRowsRead;
    /// <summary>2026-12-16: the cached holds list, an estimate of 450 bytes a row.</summary>
    IEnumerable<MemoryHolder> HoldsHolder() { int n; lock (holdRows) n = holdRows.Count; yield return new MemoryHolder("ai-holds.cache", n * 450L, n, false); }

    /// <summary>Every upload with an unfinished entry held as AI, from the queues as they are now (one poll each) and the uploads' records (read once, then kept). Not yet judged first, then the lowest score first (the likeliest to be real).
    /// <c>cachedAt</c>: when the cache last read the store; <c>built</c>: how long the first build took (ms); <c>read</c>/<c>readMs</c>: the rows and time this request spent reading (0 when it was all cached).</summary>
    public async Task<JsonObject> HoldsAsync(CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew(); long queuesMs, pollMs = 0, walkMs = 0, buildMs = 0, sortMs = 0;
        var (proc, dl) = await QueuesAsync(ct); queuesMs = sw.ElapsedMilliseconds;
        var held = new List<(string Id, string Where, double? Score, string Added)>();
        foreach (var (q, name) in new[] { (proc, "processing"), (dl, "download") })
        {
            var psw = System.Diagnostics.Stopwatch.StartNew(); await q.PollAsync(ct); pollMs += psw.ElapsedMilliseconds; psw.Restart();
            held.AddRange(q.Read(st => st.Subjects.Values.SelectMany(s => s.Entries.Values.Where(e => !e.Final && e.Hold == "ai").Select(e => (s.Id, name + "/" + e.Stage, e.HoldAiScore, e.Added))).ToList())); walkMs += psw.ElapsedMilliseconds;
        }
        var groups = held.GroupBy(h => h.Id, StringComparer.Ordinal).ToList();
        await holdsGate.WaitAsync(ct);
        try
        {
            var live = groups.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            lock (holdRows) foreach (var k in holdRows.Keys.Where(k => !live.Contains(k)).ToList()) holdRows.Remove(k);
            var now = DateTimeOffset.UtcNow; var need = new List<string>(); var addedOf = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var g in groups)
            {
                var added = g.Select(x => x.Added ?? "").DefaultIfEmpty("").Max(StringComparer.Ordinal)!; addedOf[g.Key] = added;
                if (!holdRows.TryGetValue(g.Key, out var row) || (row.Title == null && now - row.ReadAt > HoldsRetryUntitled)) need.Add(g.Key);
            }
            long readMs = 0;
            if (need.Count > 0)
            {
                var rsw = System.Diagnostics.Stopwatch.StartNew();
                var read = await ReadHoldRowsAsync(need, ct);
                foreach (var id in need) { var r = read.GetValueOrDefault(id) ?? new HoldRow { Id = id }; r.AddedSeen = addedOf[id]; r.ReadAt = now; lock (holdRows) holdRows[id] = r; }
                readMs = rsw.ElapsedMilliseconds; holdsRowsRead += need.Count; holdsCachedAt = now;
                if (holdsBuilds++ == 0) holdsBuiltMs = readMs;
            }
            var bsw = System.Diagnostics.Stopwatch.StartNew();
            var items = new List<(JsonObject O, bool Judged, double Score)>();
            foreach (var g in groups)
            {
                var r = holdRows[g.Key];
                double? score = r.Score ?? g.Select(x => x.Score).FirstOrDefault(x => x != null);
                items.Add((new JsonObject
                {
                    ["upload"] = g.Key, ["score"] = score == null ? null : Math.Round(score.Value, 3), ["verdict"] = r.Verdict, ["verdictAt"] = r.VerdictAt, ["verdictBy"] = r.VerdictBy,
                    ["title"] = r.Title, ["channel"] = r.Channel, ["duration"] = r.Duration, ["heldAt"] = g.Select(x => x.Added).Where(x => !string.IsNullOrEmpty(x)).DefaultIfEmpty("").Min(),
                    ["held"] = new JsonArray(g.Select(x => (JsonNode?)JsonValue.Create(x.Where)).ToArray()), ["url"] = "https://www.youtube.com/watch?v=" + g.Key,
                }, r.Verdict != null, score ?? 2));
            }
            buildMs = bsw.ElapsedMilliseconds; bsw.Restart();
            var sorted = new JsonArray(items.OrderBy(x => x.Judged).ThenBy(x => x.Score).Select(x => (JsonNode?)x.O).ToArray()); sortMs = bsw.ElapsedMilliseconds;
            return new JsonObject
            {
                ["stages"] = new JsonObject { ["queuesMs"] = queuesMs, ["pollMs"] = pollMs, ["walkMs"] = walkMs, ["readMs"] = readMs, ["buildMs"] = buildMs, ["sortMs"] = sortMs },
                ["count"] = items.Count, ["toReview"] = items.Count(x => !x.Judged), ["cachedAt"] = holdsCachedAt == default ? null : Protocol.Utc(holdsCachedAt), ["built"] = holdsBuiltMs, ["read"] = need.Count, ["readMs"] = readMs, ["totalMs"] = sw.ElapsedMilliseconds,
                ["holds"] = sorted,
            };
        }
        finally { holdsGate.Release(); }
    }

    /// <summary>The list's fields of the named uploads. With a media table: queries of <see cref="HoldsChunk"/> ids ($filter on the row keys, $select of the list's fields only), <see cref="HoldsParallel"/> at a time, no blob read. Without: the records, as before.</summary>
    async Task<Dictionary<string, HoldRow>> ReadHoldRowsAsync(List<string> ids, CancellationToken ct)
    {
        var res = new System.Collections.Concurrent.ConcurrentDictionary<string, HoldRow>(StringComparer.Ordinal);
        if (MediaTables.ForRead(store) is { } table)
        {
            var chunks = ids.Chunk(HoldsChunk).ToList();
            await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = HoldsParallel, CancellationToken = ct }, async (chunk, t) =>
            {
                var filter = $"PartitionKey eq '{MediaTables.Upload}' and (" + string.Join(" or ", chunk.Select(i => $"RowKey eq '{i.Replace("'", "''")}'")) + ")";
                foreach (var row in await table.QueryAsync(filter, HoldSelect, t))
                {
                    var ai = row.Section(MediaRecords.Prop("ai")); var v = Text(ai?["verdict"]) ?? row.Str("aiVerdict");
                    res[row.RowKey] = new HoldRow
                    {
                        Id = row.RowKey, Score = Num(ai?["score"]) ?? row.Num("aiScore"), Verdict = v is "real" or "ai" ? v : null, VerdictAt = Text(ai?["verdictAt"]) ?? row.Str("aiVerdictAt"), VerdictBy = Text(ai?["verdictBy"]) ?? row.Str("aiVerdictBy"),
                        Title = row.Str("title"), Channel = row.Str("channel"), Duration = row.Num("durationSeconds") is > 0 and var d ? d : null,
                    };
                }
            });
            return new Dictionary<string, HoldRow>(res, StringComparer.Ordinal);
        }
        var docs = await VideoJson.ReadManyAsync(store, paths, ids, ct);
        foreach (var id in ids)
        {
            var r = docs.GetValueOrDefault(id)?.Root; if (r == null) continue; var ai = r["ai"] as JsonObject; var yt = r["youtube"] as JsonObject; string? verdict = AiHold.Verdict(r);
            res[id] = new HoldRow { Id = id, Score = Num(ai?["score"]), Verdict = verdict, VerdictAt = Text(ai?["verdictAt"]), VerdictBy = Text(ai?["verdictBy"]), Title = Text(yt?["title"]), Channel = Text(yt?["channel"]), Duration = VideoJson.Duration(r) };
        }
        return new Dictionary<string, HoldRow>(res, StringComparer.Ordinal);
    }
    /// <summary>What the list shows (the flat fields) and the ai section (small), nothing else: not the description, not the grouping, not the other sections. The score, the verdict and who gave it come from the section when it is there.</summary>
    static readonly string[] HoldSelect = ["title", "channel", "durationSeconds", "aiScore", "aiVerdict", "aiVerdictAt", "aiVerdictBy", MediaRecords.Prop("ai")];
    static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Pictures of a held upload for a person to judge: its sample (the two segments the check looked at; ffmpeg cuts the frames), or its stored frames when it was processed. Never the whole video.</summary>
    public async Task<JsonObject> HoldFramesAsync(string upload, int count, int width, CancellationToken ct)
    {
        CheckId(upload); count = Math.Clamp(count, 2, MaxShots); width = Math.Clamp(width, 64, MaxWidth);
        SheetCommand.ISource src = await SheetCommand.SampleSource.OpenAsync(store, paths, upload, tools, ct) is { } ss ? ss
            : await SheetCommand.FramesSource.OpenAsync(store, paths, upload, tools, ct) is { } fs ? fs : throw new FileNotFoundException($"{upload} has neither a sample nor stored frames");
        await using var _ = src;
        var times = src is SheetCommand.SampleSource sm ? sm.Segments.SelectMany(s => SheetCommand.Spread(s.Start, s.End, Math.Max(1, count / sm.Segments.Count))).ToList()
            : SheetCommand.Spread(((SheetCommand.FramesSource)src).Duration * 0.03, ((SheetCommand.FramesSource)src).Duration * 0.97, count);
        var frames = new JsonArray(); var seen = new HashSet<double>();
        foreach (var t in times)
            if (await src.AtAsync(t, ct) is { } s && seen.Add(s.T)) frames.Add(new JsonObject { ["t"] = Math.Round(s.T, 2), ["timestamp"] = SheetCommand.Clock(s.T), ["jpeg"] = Convert.ToBase64String(Jpeg(s.Im, width)) });
        return new JsonObject { ["upload"] = upload, ["from"] = src.Kind, ["frames"] = frames };
    }

    /// <summary>The owner's verdict on one upload. The same call the CLI makes; nothing here decides anything.</summary>
    public async Task<JsonObject> VerdictAsync(string upload, string verdict, string? reason, string? by, CancellationToken ct)
    {
        CheckId(upload);
        if (verdict is not ("real" or "ai")) throw new ArgumentException("the verdict is real or ai");
        var who = "app" + (string.IsNullOrWhiteSpace(by) ? "" : ":" + new string(by.Trim().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').Take(40).ToArray()));
        var (proc, dl) = await QueuesAsync(ct);
        var r = await AiHold.SetVerdictAsync(proc, dl, store, paths, upload, verdict, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim().Head(200), who, false, ct);
        await holdsGate.WaitAsync(ct);
        try { lock (holdRows) if (holdRows.TryGetValue(upload, out var row)) { row.Verdict = verdict; row.VerdictBy = who; row.VerdictAt = proc.NowUtc(); } }   // the list shows it at once, no rebuild
        finally { holdsGate.Release(); }
        Log.Info($"serve: verdict {upload} {verdict} by {who}: released [{string.Join(", ", r.Released)}], held [{string.Join(", ", r.Held)}]{(r.Known ? "" : " (no video.json: nothing recorded)")}");
        return new JsonObject { ["upload"] = upload, ["verdict"] = verdict, ["recorded"] = r.Known, ["released"] = new JsonArray(r.Released.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()), ["held"] = new JsonArray(r.Held.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
    }

    // ---- routes

    /// <summary>Adds the four routes. Each is one step of the storage budget (the search step's limit) and answers like /v1/search: 400 for a bad request, 404 for something the index does not have, 503 when the store budget is spent.</summary>
    public void Map(WebApplication app, Func<HttpContext, bool> authorized, Func<HttpContext, bool>? owner = null)
    {
        owner ??= authorized;
        async Task<IResult> Run(HttpContext c, string what, Func<Task<JsonObject>> f, bool writes = false)
        {
            if (!(writes ? owner(c) : authorized(c))) return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            var meter = StoreMeter.Current;
            try
            {
                if (meter.Tripped) throw new StorageBudgetExceeded(meter.TripMessage ?? "the storage breaker is open");
                JsonObject res; long ops;
                using (meter.BeginStep(meter.Limits.StepLimitFor("search"), null)) { res = await f(); ops = meter.StepOps; }
                res["storeOps"] = ops;
                return Results.Text(res.ToJsonString(), "application/json");
            }
            catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or InvalidDataException or BadHttpRequestException or System.Text.Json.JsonException) { return Results.BadRequest(new { error = e.Message }); }   // an empty or malformed JSON body is the caller's fault (0.13.164 answered 500)
            catch (FileNotFoundException e) { return Results.Json(new { error = e.Message }, statusCode: 404); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (StorageBudgetExceeded e) { return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 503); }
            catch (QueuesLoadingException e) { return Results.Json(new { error = e.Message }, statusCode: 503); }
            catch (Exception e) { Log.Info($"serve: {what} failed: " + Redact.Sas(e.ToString())); return Results.Json(new { error = Redact.Sas(e.Message) }, statusCode: 500); }
        }
        // block bodies with a return, on purpose: `c => Run(...)` and `async c => await Run(...)` both bind to RequestDelegate, and the result is thrown away (an empty 200, no token check)
        static string Q(HttpContext c, string n) => c.Request.Query[n].ToString();
        static int I(HttpContext c, string n, int d) => Q(c, n) is { Length: > 0 } s ? int.Parse(s, CultureInfo.InvariantCulture) : d;
        static double D(HttpContext c, string n, double d) => Q(c, n) is { Length: > 0 } s ? double.Parse(s, CultureInfo.InvariantCulture) : d;
        app.MapGet("/v1/frames", async (HttpContext c) => { return await Run(c, "frames", () => FramesAsync(Q(c, "upload"), D(c, "at", 0), I(c, "around", 2), D(c, "step", 3), I(c, "width", 320), c.RequestAborted)); });
        app.MapPost("/v1/actors/search", async (HttpContext c) => { return await Run(c, "actor search", async () =>
        {
            if (!c.Request.HasFormContentType) throw new ArgumentException("multipart/form-data expected");
            var form = await c.Request.ReadFormAsync(c.RequestAborted);
            if (form.Files.GetFile("image") is not { } file) throw new ArgumentException("send an image (multipart 'image', JPEG/PNG/WebP)");
            using var ms = new MemoryStream(); await file.CopyToAsync(ms, c.RequestAborted);
            var image = ms.ToArray(); int top = I(c, "top", 5); string upload = form.TryGetValue("upload", out var up) && up.ToString().Length > 0 ? up.ToString() : Q(c, "upload");
            var found = await ActorsSearchAsync(image, top, c.RequestAborted, upload);
            Capture?.Save("actors", image, file.FileName, new JsonObject { ["top"] = top, ["upload"] = upload.Length > 0 ? upload : null }, found);
            return found;
        }); });
        app.MapGet("/v1/actors/shots", async (HttpContext c) => { return await Run(c, "actor shots", () => ShotsAsync(Q(c, "upload"), Q(c, "unit"), I(c, "count", 6), I(c, "width", 240), c.RequestAborted)); });
        app.MapGet("/v1/ai/holds", async (HttpContext c) => { return await Run(c, "ai holds", () => HoldsAsync(c.RequestAborted)); });
        app.MapGet("/v1/ai/frames", async (HttpContext c) => { return await Run(c, "ai frames", () => HoldFramesAsync(Q(c, "upload"), I(c, "count", 6), I(c, "width", 240), c.RequestAborted)); });
        app.MapPost("/v1/ai/verdict", async (HttpContext c) => { return await Run(c, "ai verdict", async () =>
        {
            var o = await System.Text.Json.JsonSerializer.DeserializeAsync<JsonObject>(c.Request.Body, cancellationToken: c.RequestAborted) ?? throw new ArgumentException("a JSON object is expected");
            return await VerdictAsync(Text(o["upload"]) ?? throw new ArgumentException("no upload"), Text(o["verdict"]) ?? "", Text(o["reason"]), Text(o["by"]), c.RequestAborted);
        }, writes: true); });
        // 0.13.164: Mark AI / Undo from the search page: one table merge per upload of the drama (serve token only)
        app.MapPost("/v1/search/exclude", async (HttpContext c) => { return await Run(c, "search exclude", async () =>
        {
            var o = await System.Text.Json.JsonSerializer.DeserializeAsync<JsonObject>(c.Request.Body, cancellationToken: c.RequestAborted) ?? throw new ArgumentException("a JSON object is expected");
            var up = Text(o["upload"]) ?? throw new ArgumentException("no upload"); CheckId(up);
            var scope = Text(o["scope"]); if (scope is not (null or "upload" or "drama")) throw new ArgumentException("scope: upload or drama");
            bool exclude = o["exclude"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) ? eb : throw new ArgumentException("exclude: true or false");
            var by = Text(o["by"]); var who = "app" + (string.IsNullOrWhiteSpace(by) ? "" : ":" + new string(by.Trim().Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.').Take(40).ToArray()));
            var why = Text(o["reason"]) is { Length: > 0 } rs ? rs.Trim().Head(200) : "ai";
            var (drama, ids) = scope == "drama" ? SearchExclusions.DramaOf((await index.GetAsync(store, paths, c.RequestAborted))?.Catalog, up) : (null, [up]);
            List<string> done;
            try { done = await Excluded.SetAsync(store, ids, exclude, who, why, c.RequestAborted); }
            catch (SearchExclusions.PartialWriteException e)
            {   // a failed table write is an error; the answer names what was written before it
                Log.Info($"serve: search {(exclude ? "exclude" : "include")} {up} failed after [{string.Join(", ", e.Written)}]: {Redact.Sas(e.Message)}");
                throw new InvalidOperationException($"the table write failed: {Redact.Sas(e.Message)}; {e.Written.Count} of {ids.Count} upload(s) written before it: [{string.Join(", ", e.Written)}]");
            }
            Log.Info($"serve: search {(exclude ? "exclude" : "include")} [{string.Join(", ", done)}]{(drama != null ? " (drama " + drama + ")" : "")} by {who}");
            return new JsonObject { ["upload"] = up, ["exclude"] = exclude, ["scope"] = scope ?? "upload", ["drama"] = drama, ["uploads"] = new JsonArray(done.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) };
        }, writes: true); });
        app.MapGet("/v1/actors/{actor}", async (HttpContext c, string actor) => { return await Run(c, "actor", () => ActorAsync(actor, c.RequestAborted)); });
    }
}
