using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.174 (owner, 2026-12-09): the entry's pictures, written with the entry: <c>entry/portraits/&lt;face&gt;.jpg</c> (about 180 px wide) per cast face and <c>entry/cover.jpg</c>.
/// Portrait: the faces call's pick (cast/cand_hs_&lt;face&gt;_&lt;k&gt;.jpg), else the cast step's cast/portrait_&lt;face&gt;.jpg.
/// Cover: one or two 359x405 panels (2 px gap, JPEG ~86), each cut around the detected face from the 360x640 still cast/cand_&lt;face&gt;_&lt;k&gt;.jpg with the same k as the portrait.
/// Who: the cast with a lead role (female lead, male lead) in cast order, up to 2; fewer: filled from second female/male lead by screen time; one: a one-panel cover; none: no cover, and why.
/// </summary>
public static class EntryPictures
{
    public const int PanelW = 359, PanelH = 405, Gap = 2, CoverQuality = 86, PortraitW = 180, PortraitQuality = 85;
    public const string CoverBlob = "entry/cover.jpg";
    public static string PortraitBlob(int face) => $"entry/portraits/{face}.jpg";
    static readonly string[] Leads = ["female lead", "male lead"], Seconds = ["second female lead", "second male lead"];

    public sealed record Pick(string Cast, int Face, string Role, string? Name);
    public sealed record Result(Dictionary<string, byte[]> Blobs, List<Pick> Cover, string? NoCover, List<string> Notes);

    /// <summary>Who is on the cover: (cast id, first face) per person. cast: entryCast items (role, faces, character); castIds: the cast id of each item (same order); screen: seconds on screen per face.</summary>
    public static (List<Pick> Picks, string? Why) CoverCast(JsonArray cast, IReadOnlyList<string> castIds, IReadOnlyDictionary<int, double> screen)
    {
        var items = cast.OfType<JsonObject>().Select((c, i) => (C: c, Id: i < castIds.Count ? castIds[i] : $"#{i}", Role: (string?)c["role"] ?? "", Face: ((JsonArray?)c["faces"])?.Select(x => (int?)x).FirstOrDefault(x => x != null))).ToList();
        var leads = items.Where(x => Leads.Contains(x.Role)).ToList();
        var faceless = leads.Where(x => x.Face == null).ToList();
        var picks = leads.Where(x => x.Face != null).Take(2).ToList();
        if (picks.Count < 2)
            picks.AddRange(items.Where(x => Seconds.Contains(x.Role) && x.Face != null).OrderByDescending(x => screen.GetValueOrDefault(x.Face!.Value)).Take(2 - picks.Count));
        var res = picks.Select(x => new Pick(x.Id, x.Face!.Value, x.Role, (string?)x.C["character"]?["en"])).ToList();
        string? why = res.Count > 0 ? null
            : leads.Count == 0 && !items.Any(x => Seconds.Contains(x.Role)) ? "no lead or second lead in the cast"
            : "no lead or second lead has a face matched" + (faceless.Count > 0 ? $" ({string.Join(", ", faceless.Select(x => x.Role + " " + (string?)x.C["character"]?["en"]))} has none)" : "");
        return (res, why);
    }

    /// <summary>The panel window over a still: full width, the panel's aspect, the face centre 40% down the window (build208.py crop_of). Returns (y, height).</summary>
    public static (double Y, double H) CropOf(int w, int h, FaceDet f)
    {
        double ph = Math.Min(h, Math.Round(w * (double)PanelH / PanelW)); double cy = f.Y + f.H / 2;
        return (Math.Min(Math.Max(0, cy - 0.40 * ph), h - ph), ph);
    }

    /// <summary>True when the still is wider than the panel (w/h &gt; 359/405): the window is then chosen by height.</summary>
    public static bool IsLandscape(int w, int h) => (double)w * PanelH > (double)h * PanelW;

    /// <summary>Owner, 2026-12-20: the full window over a still. Portrait (or panel-shaped) stills: today's full-width window (<see cref="CropOf"/>). Landscape stills: full height, width = h*359/405, centred on the face's x centre and clamped to the frame's sides; no zoom, the sides are trimmed, so faces are not squashed. Returns (x, y, width, height).</summary>
    public static (double X, double Y, double W, double H) Window(int w, int h, FaceDet f, double[]? sub = null)
    {
        if (!IsLandscape(w, h)) { var (y, ph) = CropOf(w, h, f); return (0, y, w, ph); }
        double pw = Math.Min(w, h * (double)PanelW / PanelH); double cx = f.X + f.W / 2;
        double x0 = Math.Min(Math.Max(0, cx - pw / 2), w - pw);
        // owner, 2026-12-20: a burned-in subtitle line (the candidate's sub box) inside the window: the window gets shorter so it ends above the line (the face, with an 8% margin, must stay in), its width follows from the panel's aspect.
        if (sub is { Length: 4 } && sub[3] > 0 && sub[1] > 0 && sub[1] < h && sub[0] < x0 + pw && sub[0] + sub[2] > x0)
        {
            double top = sub[1], nh = top, npw = Math.Min(w, nh * PanelW / PanelH);
            double nx = Math.Min(Math.Max(0, cx - npw / 2), w - npw);
            if (f.Y - 0.08 * f.H >= 0 && f.Y + f.H <= top && f.X >= nx && f.X + f.W <= nx + npw) return (nx, 0, npw, nh);   // else the face would no longer fit: leave the line
        }
        return (x0, 0, pw, h);
    }

    /// <summary>The detection belonging to the candidate (nearest its stored box centre); null when the still has no face.</summary>
    public static FaceDet? FaceIn(List<FaceDet> dets, double[]? box)
    {
        if (dets.Count == 0) return null;
        if (box is not { Length: 4 }) return dets.OrderByDescending(d => d.W * d.H).First();
        double cx = box[0] + box[2] / 2, cy = box[1] + box[3] / 2;
        return dets.OrderBy(d => Math.Abs(d.X + d.W / 2 - cx) + Math.Abs(d.Y + d.H / 2 - cy)).First();
    }

    /// <summary>Owner, 2026-12-10: a burned-in subtitle line (the candidate's stored "sub" box) inside the panel: move the window up so it ends above the line, when the face (with a small margin) still fits; else leave it.</summary>
    public static double AvoidSub(double y, double ph, FaceDet f, double[]? sub)
    {
        if (sub is not { Length: 4 } || sub[3] <= 0) return y;
        double top = sub[1], bottom = sub[1] + sub[3];
        if (bottom <= y || top >= y + ph) return y;              // the line is outside the window
        double ny = top - ph;                                     // the window ends where the line starts
        if (ny < 0) return y;
        return f.Y - 0.08 * f.H >= ny && f.Y + f.H <= top ? ny : y;   // the whole face (and a little above it) must stay in, above the line
    }

    public static Rgb Panel(Rgb still, FaceDet? f, double[]? sub = null)
    {
        var face = f ?? new FaceDet(0, still.H * 0.3f, still.W, still.H * 0.2f, 0, []);   // no face found: the upper part of the still
        var (x, y, pw, ph) = Window(still.W, still.H, face, f != null ? sub : null);
        if (f != null && !IsLandscape(still.W, still.H)) y = AvoidSub(y, ph, face, sub);   // landscape: full height, nothing to move vertically
        return Imaging.CropResizeLanczos(still, x, y, pw, ph, PanelW, PanelH);
    }

    public static byte[] Compose(IReadOnlyList<Rgb> panels)
    {
        int w = panels.Count * PanelW + (panels.Count - 1) * Gap; var o = Rgb.Blank(w, PanelH);
        for (int y = 0; y < PanelH; y++) for (int x = PanelW; x < PanelW + Gap && panels.Count > 1; x++) { int i = (y * w + x) * 3; o.Data[i] = 40; o.Data[i + 1] = 44; o.Data[i + 2] = 42; }
        for (int p = 0; p < panels.Count; p++)
            for (int y = 0; y < PanelH; y++) Buffer.BlockCopy(panels[p].Data, y * PanelW * 3, o.Data, (y * w + p * (PanelW + Gap)) * 3, PanelW * 3);
        return Imaging.EncodeJpeg(o, CoverQuality);
    }

    public static byte[] Small(byte[] jpg)
    {
        var im = Imaging.DecodeJpeg(jpg); if (im.W <= PortraitW) return jpg;
        return Imaging.EncodeJpeg(Imaging.CropResizeLanczos(im, 0, 0, im.W, im.H, PortraitW, Math.Max(1, (int)Math.Round(im.H * (double)PortraitW / im.W))), PortraitQuality);
    }

    /// <summary>Builds the pictures of an entry row (entryCast, entryFaces) from the upload's cast.zip (src) and adds them to the plan's blobs and row (entryCover, entryCoverCast, entryCoverWhy).</summary>
    public static async Task<Result> AddAsync(Entry.Plan plan, IJobSource src, IReadOnlyDictionary<int, double> screen, IFaceDetector? det, CancellationToken ct)
    {
        var row = plan.Row; var notes = new List<string>(); var blobs = new Dictionary<string, byte[]>();
        var cast = JsonNode.Parse((string?)row["entryCast"] ?? "[]") as JsonArray ?? [];
        var faces = (JsonNode.Parse((string?)row["entryFaces"] ?? "[]") as JsonArray ?? []).OfType<JsonObject>().Where(f => f["face"] is JsonValue).ToList();
        var pickK = faces.Where(f => f["portrait"]?["k"] is JsonValue).ToDictionary(f => (int)f["face"]!, f => (int)f["portrait"]!["k"]!);
        var castOf = faces.Where(f => (string?)f["c"] is { Length: > 0 }).GroupBy(f => (int)f["face"]!).ToDictionary(g => g.Key, g => (string)g.First()["c"]!);
        var castIds = cast.OfType<JsonObject>().Select((c, i) => (string?)c["c"] ?? ((JsonArray?)c["faces"])?.Select(x => (int?)x).Where(x => x != null && castOf.ContainsKey(x.Value)).Select(x => castOf[x!.Value]).FirstOrDefault() ?? $"#{i}").ToList();
        // portraits: every face of the cast
        foreach (var f in cast.OfType<JsonObject>().SelectMany(c => ((JsonArray?)c["faces"] ?? []).Select(x => (int?)x)).OfType<int>().Distinct())
        {
            byte[]? b = pickK.TryGetValue(f, out var k) ? await src.ReadAsync($"cast/cand_hs_{f}_{k}.jpg", ct) : null;
            string by = b != null ? "pick" : "code";
            b ??= await src.ReadAsync($"cast/portrait_{f}.jpg", ct);
            if (b == null) { notes.Add($"face {f}: no portrait in cast.zip"); continue; }
            blobs[PortraitBlob(f)] = Small(b); notes.Add($"face {f}: portrait ({by})");
        }
        var (picks, why) = CoverCast(cast, castIds, screen);
        var panels = new List<Rgb>(); var shown = new List<Pick>();
        foreach (var p in picks)
        {
            int k; double[]? box = null;
            var cand = await src.ReadAsync($"cast/cand_{p.Face}.json", ct) is { } cb ? JsonNode.Parse(cb) as JsonArray : null;
            if (pickK.TryGetValue(p.Face, out var pk)) k = pk;
            else if (cand?.OfType<JsonObject>().OrderByDescending(c => (double?)c["quality"] ?? 0).FirstOrDefault() is { } best) k = (int)best["k"]!;
            else { notes.Add($"cover: {p.Role} {p.Name} (face {p.Face}) has no candidate still"); continue; }
            var ck = cand?.OfType<JsonObject>().FirstOrDefault(c => (int?)c["k"] == k);
            box = (ck?["box"] as JsonArray)?.Select(v => v!.GetValue<JsonElement>().GetDouble()).ToArray();
            var sub = (ck?["sub"] as JsonArray)?.Select(v => v!.GetValue<JsonElement>().GetDouble()).ToArray();
            if (await src.ReadAsync($"cast/cand_{p.Face}_{k}.jpg", ct) is not { } sb) { notes.Add($"cover: no still cand_{p.Face}_{k}"); continue; }
            var still = Imaging.DecodeJpeg(sb); var fd = det == null ? null : FaceIn(det.Detect(still), box);
            if (fd == null && box is { Length: 4 }) fd = new FaceDet((float)box[0], (float)box[1], (float)box[2], (float)box[3], 0, []);
            panels.Add(Panel(still, fd, sub)); shown.Add(p);
            notes.Add($"cover: {p.Role} {p.Name} ({p.Cast}, face {p.Face}, still k={k}{(pickK.ContainsKey(p.Face) ? ", the portrait's" : ", best quality: no pick")}{(fd == null ? ", no face found" : "")})");
        }
        if (panels.Count > 0) { blobs[CoverBlob] = Compose(panels); row["entryCover"] = CoverBlob; row["entryCoverWhy"] = ""; }
        else { row["entryCover"] = ""; row["entryCoverWhy"] = why ?? "no usable still of the cover cast"; notes.Add("no cover: " + row["entryCoverWhy"]); }
        row["entryCoverCast"] = new JsonArray(shown.Select(s => (JsonNode?)s.Cast).ToArray()).ToJsonString();
        foreach (var (n, b) in blobs) plan.Blobs[n] = b;
        return new Result(blobs, shown, panels.Count > 0 ? null : (string?)row["entryCoverWhy"], notes);
    }
}
