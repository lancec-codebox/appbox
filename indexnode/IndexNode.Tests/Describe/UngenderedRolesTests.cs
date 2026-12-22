using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

/// <summary>Owner decision 2026-12-21: cast roles are ungendered; the gender is a private hint; the cover is the first two lead rows; relabel-roles rewrites old entries.</summary>
public class UngenderedRolesTests
{
    [Fact] public void Legacy_labels_normalise_and_keep_their_gender_as_a_hint()
    {
        Assert.Equal("lead", RoleLabels.Normalize("female lead")); Assert.Equal("lead", RoleLabels.Normalize("male lead"));
        Assert.Equal("second lead", RoleLabels.Normalize("second female lead")); Assert.Equal("second lead", RoleLabels.Normalize("second male lead"));
        Assert.Equal("main", RoleLabels.Normalize("main"));
        Assert.Equal("f", RoleLabels.LegacyGender("second female lead")); Assert.Equal("m", RoleLabels.LegacyGender("male lead")); Assert.Null(RoleLabels.LegacyGender("lead"));
        Assert.Equal("f", RoleLabels.Hint(JsonValue.Create("Female"))); Assert.Equal("m", RoleLabels.Hint(JsonValue.Create("m"))); Assert.Null(RoleLabels.Hint(JsonValue.Create("x")));
    }

    [Fact] public void The_vocabulary_has_no_gendered_role()
    {
        Assert.DoesNotContain(Cast.Roles, r => r.Contains("female") || r.Contains("male"));
        Assert.DoesNotContain(Entry.Roles, r => r.Contains("female") || r.Contains("male"));
    }

    [Fact] public void Collapse_ranks_a_legacy_lead_above_supporting_and_ungenders_it()
    {
        var cast = (JsonArray)JsonNode.Parse("""[{"c":"c1","role":"supporting"},{"c":"c2","role":"male lead","faces":[1]}]""")!;
        Assert.Equal(1, Cast.Collapse(cast, new Dictionary<string, string> { ["c2"] = "c1" }));
        Assert.Equal("lead", (string?)cast[0]!["role"]);
    }

    [Fact] public void FacePairer_reads_the_private_hint_before_the_old_label_and_the_who_text()
    {
        Assert.Equal("m", FacePairer.RosterGender(JsonNode.Parse("""{"gender":"m","who":"she is a queen"}""")!.AsObject(), "lead"));
        Assert.Equal("f", FacePairer.RosterGender(JsonNode.Parse("""{"who":"he"}""")!.AsObject(), "female lead"));
        Assert.Equal("f", FacePairer.RosterGender(JsonNode.Parse("""{"who":"she is the queen's maid"}""")!.AsObject(), "lead"));
    }

    [Fact] public void Cover_is_the_first_two_lead_rows_in_roster_order_with_no_second_lead_fallback()
    {
        JsonObject C(string id, string role, int face) => new() { ["c"] = id, ["role"] = role, ["character"] = new JsonObject { ["en"] = id }, ["faces"] = new JsonArray(face) };
        var cast = new JsonArray(C("c1", "supporting", 0), C("c2", "lead", 1), C("c3", "second lead", 2), C("c4", "lead", 3), C("c5", "lead", 4));
        var (p, _) = EntryPictures.CoverCast(cast, ["c1", "c2", "c3", "c4", "c5"], new Dictionary<int, double>());
        Assert.Equal(["c2", "c4"], p.Select(x => x.Cast));
    }

    [Fact] public void Relabel_rewrites_only_the_role_text_and_counts_the_changes()
    {
        var before = "[{\"c\":\"c1\",\"role\":\"female lead\",\"who\":\"the male lead's sister\"},{\"role\":\"second male lead\"},{\"role\":\"male lead\"},{\"role\":\"main\"}]";
        var (after, ch) = RelabelRolesCommand.Relabel(before);
        Assert.Equal("[{\"c\":\"c1\",\"role\":\"lead\",\"who\":\"the male lead's sister\"},{\"role\":\"second lead\"},{\"role\":\"lead\"},{\"role\":\"main\"}]", after);
        Assert.Equal(1, ch["female lead -> lead"]); Assert.Equal(1, ch["male lead -> lead"]); Assert.Equal(1, ch["second male lead -> second lead"]);
        var (again, ch2) = RelabelRolesCommand.Relabel(after);
        Assert.Empty(ch2); Assert.Equal(after, again);
    }

    [Fact] public void Relabel_keeps_the_rest_of_the_entry_cast_byte_identical()
    {
        var before = "[{\"role\" : \"male lead\",\"character\":{\"en\":\"Gu \\u9876\",\"zh\":\"顾\"},\"faces\":[3],\"portrait\":null}]";
        var (after, _) = RelabelRolesCommand.Relabel(before);
        Assert.Equal(before.Replace("male lead", "lead"), after);
    }

    [Fact] public void Relabel_record_bumps_the_version_and_adds_the_roles_ungendered_row()
    {
        var row = new TableRow("p", "r", null, new JsonObject { ["entryVersion"] = 3, ["entryProblems"] = "{\"problems\":[],\"found\":0,\"repaired\":0}" });
        var p = RepairRecord.Props(row, new JsonObject { ["entryCast"] = "[]" }, RelabelRolesCommand.Source, "cast", "cast.role", "x");
        Assert.Equal(4.0, (double)p["entryVersion"]!); Assert.Contains("roles:ungendered", (string)p["entryProblems"]!);
        Assert.Equal(["entryCast", "entryProblems", "entryVersion"], p.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
    }
}
