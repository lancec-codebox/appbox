using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.170: the describe stage's gather, shared by the queue stage and `describe run --job &lt;id&gt;`: reads the upload's inputs from the store and writes the export folder the windowed flow
/// reads (roster export with images, face frames, the step prompts' rule parts, the tags prompt from the rules file). Writes only <c>dir</c> (the lane's work folder); never writes the store.
/// The faces prompt needs a roster, so it is built after the windows from the windowed (or fixed) roster: <see cref="FacesPrompt"/>.
/// </summary>
public static class DescribeGather
{
    public const int Scenes = 4, FrameLong = 384, SheetWidth = 330;

    public sealed record Result(string Dir, bool Frames, string? FramesNote);

    /// <summary>The stage zips the describe gather reads, each for one reason; nothing else is opened (a listing of the upload's folder opens only these):
    /// download.zip: info.json, description.txt, thumb.jpg, the uploader's subs/, downloaded.json (duration);
    /// ocrsubs.zip: ocr/subs.zh.vtt and ocr/subs.en.vtt (burned-in text); transcribe.zip: asr/&lt;model&gt;.zh.vtt (speech);
    /// cast.zip: cast/clusters.json, faces.json, credits.json, sheet_&lt;id&gt;.jpg (roster and face hints), faces.f16, cand_&lt;id&gt;.json, cand_hs_*.jpg, portrait_*.jpg (P2 portrait-pick ranking);
    /// comments.zip: comments/*.json (actor names); frames.zip: frames/manifest.json, frames/NNNN.json and .mjpeg (the face frames).
    /// Not read: sscd.zip (dedupe vectors and the pruned frame index; the face frames use frames.zip's own index), thumbs.zip, centers.zip, sync.zip, describe.zip, translate.zip.
    /// Inside the scope every listed zip is ONE whole GET (no head / meta / tags per member, no range series).</summary>
    public static readonly string[] Zips = ["download.zip", "ocrsubs.zip", "transcribe.zip", "cast.zip", "comments.zip", "frames.zip"];

    public static async Task<Result> RunAsync(IStore raw, Paths paths, string id, string dir, DescribeRules rules, CancellationToken ct)
    {
        using var only = StageZipStore.OnlyZips(Zips);
        Directory.CreateDirectory(dir);
        var zip = StageZipStore.Wrap(raw);
        async Task<JsonObject?> VideoOf(string u) => await raw.GetAsync(paths.Video(u, "video.json"), ct) is { } b ? JsonNode.Parse(b.Data) as JsonObject : null;
        var video = await VideoOf(id) ?? throw new InvalidOperationException($"no upload {id} (no videos/{id}/video.json)");
        await Entry.ExportAsync(new StoreJob(zip, paths, id), video, dir, ct, async u => (string?)(await VideoOf(u))?["youtube"]?["title"], withImages: true, step: "roster");
        bool frames = false; string? note = null;
        if (File.Exists(Path.Combine(dir, "faces.json")))
            try { frames = await FaceFrames.ExportAsync(zip, paths, id, dir, Scenes, FrameLong, ct) > 0; }
            catch (Exception e) when (e is InvalidOperationException or FileNotFoundException) { note = "face frames: " + e.Message; }   // then the crops sheets stand in (as describe faces without frames)
        await PicksAsync(new StoreJob(zip, paths, id), dir, ct);
        WriteStepPrompts(dir, rules);
        return new Result(dir, frames, note);
    }

    /// <summary>P2: the portrait-pick inputs, from the same cast.zip (already one whole GET in this scope, so no new store read): picks/<face>.json (each candidate's cosine to the
    /// face's centroid, the code pick) and the head shots picks/hs_<face>_<k>.jpg, picks/code_<face>.jpg. Nothing when the cast files or faces.f16 are missing (the old sheet then stands).</summary>
    public static async Task PicksAsync(IJobSource src, string dir, CancellationToken ct)
    {
        if (await src.ReadAsync("cast/clusters.json", ct) is not { } cb || await src.ReadAsync("cast/faces.json", ct) is not { } fb || await src.ReadAsync("cast/faces.f16", ct) is not { Length: > 0 } f16) return;
        var cands = new Dictionary<int, JsonArray?>();
        foreach (var c in (JsonNode.Parse(cb)?["clusters"] as JsonArray ?? []).OfType<JsonObject>().Where(c => (bool?)c["main"] == true))
            cands[(int)c["id"]!] = await src.ReadAsync($"cast/cand_{(int)c["id"]!}.json", ct) is { } j ? JsonNode.Parse(j) as JsonArray : null;
        var inputs = PortraitRank.Inputs((JsonObject)JsonNode.Parse(cb)!, (JsonObject)JsonNode.Parse(fb)!, f16, id => cands.GetValueOrDefault(id));
        var pd = Path.Combine(dir, "picks"); Directory.CreateDirectory(pd);
        foreach (var (face, inp) in inputs)
        {
            foreach (var c in (inp["cands"] as JsonArray)!.OfType<JsonObject>())
                if (await src.ReadAsync($"cast/cand_hs_{face}_{(int)c["k"]!}.jpg", ct) is { } b) await File.WriteAllBytesAsync(Path.Combine(pd, $"hs_{face}_{(int)c["k"]!}.jpg"), b, ct);
            if (await src.ReadAsync($"cast/portrait_{face}.jpg", ct) is { } pb) await File.WriteAllBytesAsync(Path.Combine(pd, $"code_{face}.jpg"), pb, ct);
            await File.WriteAllTextAsync(Path.Combine(pd, $"{face}.json"), inp.ToJsonString(), ct);
        }
    }

    /// <summary>The step prompt files the flow reads only the rule part of ("## What to write" up to "## Your reply"; tags: from "# The task"), from the node's prompt files and the rules file.</summary>
    public static void WriteStepPrompts(string dir, DescribeRules rules)
    {
        var yt = (JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "manifest.json"))) as JsonObject)?["youtube"];
        var youtube = $"\n  title: {(string?)yt?["title"]}\n  description: {((string?)yt?["description"] ?? "(none)").Replace("\n", "\n  ")}";
        var s = PromptFile.Load("summary"); var c = PromptFile.Load("cast");
        Directory.CreateDirectory(Path.Combine(dir, Summary.Folder)); Directory.CreateDirectory(Path.Combine(dir, Cast.Folder));
        TextFile.WriteAllText(Path.Combine(dir, Summary.Folder, "plot.prompt.md"), s.Fill("plotRules", ("soft", Summary.SoftWords.ToString())).TrimEnd() + "\n\n" + s.Text("plotAnswer").TrimEnd() + "\n");
        TextFile.WriteAllText(Path.Combine(dir, Summary.Folder, "description.prompt.md"), s.Fill("descRules", ("youtube", youtube)).TrimEnd() + "\n\n" + s.Text("descAnswer").TrimEnd() + "\n");
        TextFile.WriteAllText(Path.Combine(dir, Cast.Folder, "prompt.md"), c.Text("rules").TrimEnd() + "\n\n" + c.Text("answer").TrimEnd() + "\n");
        rules.WriteTagsPrompt(dir, "");
    }

    /// <summary>The faces prompt (faces/prompt.json) from the run's roster: written as the export's roster.checked.json first, which the faces prompt reads. False when the export has no faces.</summary>
    public static bool FacesPrompt(string dir, JsonObject roster)
    {
        if (!File.Exists(Path.Combine(dir, "faces.json"))) return false;
        TextFile.WriteAllText(Path.Combine(dir, Roster.CheckedFile), roster.ToJsonString(Roster.Pretty));
        return Chunks.FacesPrompt(dir, Scenes, 6, SheetWidth).Count > 0;
    }
}
