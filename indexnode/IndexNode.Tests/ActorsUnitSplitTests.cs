using System.Text.Json.Nodes;
using Xunit;
using static IndexNode.Tests.ActorsBuildTests;

namespace IndexNode.Tests;

/// <summary>0.13.101 (owner, 2026-11-28: actor 906 was joined through a face cluster holding two people): the cast repair cuts a cluster whose two halves are alike in mbf (over the 0.60 split cut) but under 0.64 alike in r50.</summary>
public class ActorsUnitSplitTests
{
    static readonly Paths P = new("index/");
    static ActorsStage StageOn(FakeStore fs, bool split = true, bool rebuild = false) => new(fs, null, 0.64) { MakeR50 = () => new ColourEmbedder(), Decode = Imaging.DecodeJpeg, SplitUnits = split, Rebuild = rebuild };
    static Task Group(FakeStore fs, string id) => VideoJson.UpdateAsync(fs, P, id, r => r["grouping"] = new JsonObject { ["v"] = 1, ["proposal"] = new JsonObject { ["kind"] = "new", ["joinUpload"] = null, ["mixed"] = false }, ["retainedFile"] = null, ["seq"] = null }, default);
    static async Task<UnitDoc> Units(FakeStore fs, string id) => UnitDoc.FromBytes((await fs.GetAsync(ActorsData.UnitFile(P, id), default))!.Data, id);
    static async Task<R50Doc> R50(FakeStore fs, string id) => R50Doc.FromBytes((await fs.GetAsync(ActorsData.R50File(P, id), default))!.Data, id);

    [Fact]
    public async Task A_cluster_of_two_people_alike_in_mbf_but_not_in_r50_becomes_two_units_and_one_person_stays_one()
    {
        var fs = new FakeStore(); var io = new ActorsIO(fs, P);
        // dM: 60 faces in ONE cluster: 30 of person A (red) and 30 of person B (blue), 0.72 alike in mbf; dS: 60 faces of one person on two frames of nearly the same colour
        await Drama(fs, "dM", WithCos(1, 1), (220, 40, 40), n: 60, seed: 3, second: ((40, 40, 220), WithCos(0.72, 2))); await Group(fs, "dM");
        await Drama(fs, "dS", WithCos(1, 1), (220, 40, 40), n: 60, seed: 4, second: ((210, 60, 50), WithCos(0.72, 2))); await Group(fs, "dS");
        var off = await StageOn(fs, split: false).RepairAsync(io, "dM", false, 2, default, null, new Dictionary<string, string>());
        Assert.Equal(1, off.Units); Assert.Equal(60, (await Units(fs, "dM")).Units[0].N);   // the mbf rule alone keeps it whole (halves over 0.60 alike)
        var on = await StageOn(fs, rebuild: true).RepairAsync(io, "dM", false, 2, default, null, new Dictionary<string, string>());
        Assert.Equal(2, on.Units); var doc = await Units(fs, "dM"); Assert.Equal(["dM#0", "dM#1"], doc.Units.Select(u => u.Key).ToArray()); Assert.Equal([30, 30], doc.Units.Select(u => u.N).ToArray());
        Assert.All(doc.Units, u => Assert.Single(u.Faces.Select(i => i % 2).Distinct()));   // each unit is one person (even faces A, odd faces B)
        var r = await R50(fs, "dM"); Assert.Equal(2, r.Units.Count); Assert.True(CastLogic.Cosine(r.Units["dM#0"], r.Units["dM#1"]) < 0.64);
        var same = await StageOn(fs).RepairAsync(io, "dS", false, 2, default, null, new Dictionary<string, string>());
        Assert.Equal(1, same.Units); Assert.Equal(60, (await Units(fs, "dS")).Units[0].N);   // alike in r50 too: one person, one unit
    }
}
