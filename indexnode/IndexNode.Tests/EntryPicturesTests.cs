using System.Text.Json.Nodes;
using Xunit;

namespace IndexNode.Tests;

public class EntryPicturesTests
{
    static JsonObject C(string id, string role, params int[] faces) => new() { ["c"] = id, ["role"] = role, ["character"] = new JsonObject { ["en"] = id.ToUpperInvariant() }, ["faces"] = new JsonArray(faces.Select(f => (JsonNode?)f).ToArray()) };
    static (List<EntryPictures.Pick> P, string? Why) Cover(Dictionary<int, double>? screen, params JsonObject[] cast) =>
        EntryPictures.CoverCast(new JsonArray(cast), cast.Select(c => (string)c["c"]!).ToList(), screen ?? new());

    [Fact] public void Two_female_leads_and_no_male_lead_both_go_on_the_cover_in_cast_order()
    {
        var (p, why) = Cover(null, C("c1", "female lead", 0), C("c2", "female lead", 1), C("c3", "supporting", 2));
        Assert.Equal(["c1", "c2"], p.Select(x => x.Cast)); Assert.Null(why);
    }

    [Fact] public void At_most_two_leads_in_cast_order()
    {
        var (p, _) = Cover(null, C("c1", "male lead", 4), C("c2", "female lead", 1), C("c3", "female lead", 2));
        Assert.Equal(["c1", "c2"], p.Select(x => x.Cast));
    }

    [Fact] public void One_lead_is_filled_from_the_second_leads_by_screen_time()
    {
        var (p, _) = Cover(new() { [5] = 30, [6] = 300 }, C("c1", "female lead", 0), C("c2", "second male lead", 5), C("c3", "second female lead", 6));
        Assert.Equal(["c1", "c3"], p.Select(x => x.Cast));
    }

    [Fact] public void A_heroine_alone_gets_a_one_person_cover()
    {
        var (p, why) = Cover(null, C("c1", "female lead", 0), C("c2", "supporting", 1));
        Assert.Single(p); Assert.Null(why);
    }

    [Fact] public void No_lead_and_no_second_lead_means_no_cover_with_a_reason()
    {
        var (p, why) = Cover(null, C("c1", "supporting", 0));
        Assert.Empty(p); Assert.Contains("no lead", why);
    }

    [Fact] public void A_lead_without_a_face_is_named_in_the_reason()
    {
        var (p, why) = Cover(null, C("c1", "female lead"));
        Assert.Empty(p); Assert.Contains("female lead C1", why);
    }

    [Fact] public void One_panel_cover_is_one_panel_wide_and_two_are_two_plus_the_gap()
    {
        var panel = Rgb.Blank(EntryPictures.PanelW, EntryPictures.PanelH);
        Assert.Equal(EntryPictures.PanelW, Imaging.DecodeJpeg(EntryPictures.Compose([panel])).W);
        Assert.Equal(2 * EntryPictures.PanelW + EntryPictures.Gap, Imaging.DecodeJpeg(EntryPictures.Compose([panel, panel])).W);
    }

    [Fact] public void The_crop_moves_up_off_a_subtitle_line_when_the_face_still_fits()
    {
        var f = new FaceDet(120, 100, 120, 160, 0, []);
        var (y, ph) = EntryPictures.CropOf(360, 640, f);
        Assert.True(y + ph > 420);                                         // the plain window reaches into the line at 420..480
        var ny = EntryPictures.AvoidSub(y, ph, f, [50, 420, 260, 60]);
        Assert.True(ny + ph <= 420 + 0.001); Assert.True(ny <= f.Y);
    }

    [Fact] public void The_crop_stays_when_moving_up_would_cut_the_face()
    {
        var f = new FaceDet(120, 300, 120, 160, 0, []);
        var (y, ph) = EntryPictures.CropOf(360, 640, f);
        Assert.Equal(y, EntryPictures.AvoidSub(y, ph, f, [50, 440, 260, 60]));   // the line crosses the face: leave it
        Assert.Equal(y, EntryPictures.AvoidSub(y, ph, f, null));
    }
}

public class EntryDramaTests
{
    static GroupSet Set(string? canonical, params string[] members) => new() { Groups = [new DramaGroup { Id = "g1", Canonical = canonical, Members = members.Select(m => new GroupMember { Upload = m }).ToList() }] };

    [Fact] public void A_described_non_canonical_is_the_groups_entry()
    {
        var d = EntryDrama.For(Set("A", "A", "B"), "B");
        Assert.Equal("g1", d.DramaKey); Assert.Equal("A", d.Canonical);
    }

    [Fact] public void A_group_without_a_canonical_still_gets_its_entry() => Assert.Equal("g1", EntryDrama.For(Set(null, "A"), "A").DramaKey);

    [Fact] public void An_upload_in_no_group_is_keyed_by_itself() => Assert.Equal("Z", EntryDrama.For(Set("A", "A"), "Z").DramaKey);

    [Fact] public void Only_the_canonical_is_picked_to_describe()
    {
        Assert.True(EntryDrama.ShouldDescribe(Set("A", "A", "B"), "A", out _));
        Assert.False(EntryDrama.ShouldDescribe(Set("A", "A", "B"), "B", out _));
        Assert.True(EntryDrama.ShouldDescribe(Set(null, "A", "B"), "B", out _));
    }

    [Fact] public void Two_described_in_one_group_prefer_the_canonical()
    {
        var l = EntryDrama.Winners(Set("A", "A", "B"), new Dictionary<string, double> { ["A"] = 1, ["B"] = 99 });
        Assert.Equal("A", l["B"]); Assert.False(l.ContainsKey("A"));
    }

    [Fact] public void Two_described_without_the_canonical_prefer_more_screen_time()
    {
        var l = EntryDrama.Winners(Set("C", "A", "B", "C"), new Dictionary<string, double> { ["A"] = 10, ["B"] = 30 });
        Assert.Equal("B", l["A"]); Assert.Single(l);
    }

    [Fact] public async Task No_groups_in_the_store_is_an_error()
    {
        var store = new FakeStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => EntryDrama.LoadAsync(store, new Paths("index/"), CancellationToken.None));
    }
}

public class DescribeImportVersionTests
{
    static TableRow Row(object? v, string? s) { var o = new JsonObject(); if (v != null) o["entryVersion"] = JsonValue.Create(v); if (s != null) o["entrySource"] = s; return new("upload", "u", null, o); }
    static JsonObject Plan(string s) => new() { ["entryVersion"] = Entry.EntryVersion, ["entrySource"] = s };

    [Fact] public void Same_version_and_source_is_skipped() => Assert.True(DescribeImport.Current(Row((double)Entry.EntryVersion, "x"), Plan("x")));
    [Fact] public void An_int_version_from_code_counts_too() => Assert.True(DescribeImport.Current(Row(Entry.EntryVersion, "x"), Plan("x")));
    [Fact] public void An_older_version_is_written() => Assert.False(DescribeImport.Current(Row(3.0, "x"), Plan("x")));
    [Fact] public void Another_source_is_written() => Assert.False(DescribeImport.Current(Row((double)Entry.EntryVersion, "y"), Plan("x")));
    [Fact] public void No_row_is_written() => Assert.False(DescribeImport.Current(null, Plan("x")));
}
