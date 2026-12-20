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

    // owner, 2026-12-20: a landscape still gets a window chosen by height, so faces are not squashed into the 359x405 panel
    [Fact] public void A_landscape_still_gets_a_full_height_window_the_panels_shape_centred_on_the_face()
    {
        var f = new FaceDet(400, 100, 60, 80, 0, []);                 // face centre x = 430
        var (x, y, w, h) = EntryPictures.Window(640, 360, f);
        Assert.True(EntryPictures.IsLandscape(640, 360));
        Assert.Equal(0, y); Assert.Equal(360, h);
        Assert.Equal(360.0 * 359 / 405, w, 3);                         // 319.17 px
        Assert.Equal(430, x + w / 2, 3);
        Assert.Equal(359.0 / 405, w / h, 3);                           // the panel's aspect: no squash
    }

    [Theory]
    [InlineData(10, 0)]                                                // a face at the left edge: clamped to the left side
    [InlineData(630, 1)]                                               // at the right edge: clamped to the right side
    public void A_landscape_window_is_clamped_to_the_frames_sides(int faceX, int side)
    {
        var (x, _, w, _) = EntryPictures.Window(640, 360, new FaceDet(faceX - 20, 100, 40, 60, 0, []));
        Assert.Equal(side == 0 ? 0 : 640 - w, x, 3);
        Assert.InRange(x, 0, 640 - w);
    }

    // owner, 2026-12-20: a subtitle line inside a landscape window makes the window shorter (it ends above the line), the width follows the panel's aspect
    [Fact] public void A_landscape_window_ends_above_a_subtitle_line_inside_it()
    {
        var f = new FaceDet(300, 60, 60, 80, 0, []);                        // face y 60..140, centre x 330
        var (x, y, w, h) = EntryPictures.Window(640, 360, f, [200, 280, 240, 40]);   // the line at y 280..320 lies inside the full-height window
        Assert.Equal(0, y); Assert.Equal(280, h);
        Assert.Equal(280.0 * 359 / 405, w, 3); Assert.Equal(359.0 / 405, w / h, 3);
        Assert.Equal(330, x + w / 2, 3);
        Assert.True(f.Y - 0.08 * f.H >= y && f.Y + f.H <= y + h);
    }

    [Fact] public void A_landscape_window_keeps_the_line_when_the_face_would_not_fit_above_it()
    {
        var f = new FaceDet(300, 150, 60, 100, 0, []);                      // face y 150..250: the line at 200 crosses it
        var plain = EntryPictures.Window(640, 360, f);
        Assert.Equal(plain, EntryPictures.Window(640, 360, f, [200, 200, 240, 40]));
        var g = new FaceDet(300, 60, 60, 80, 0, []);
        Assert.Equal(EntryPictures.Window(640, 360, g), EntryPictures.Window(640, 360, g, [10, 280, 40, 30]));   // a line outside the window's columns: untouched
        Assert.Equal(EntryPictures.Window(640, 360, g), EntryPictures.Window(640, 360, g, null));
    }

    [Fact] public void A_portrait_still_keeps_the_full_width_window()
    {
        var f = new FaceDet(120, 100, 120, 160, 0, []);
        var (x, y, w, h) = EntryPictures.Window(360, 640, f);
        var (cy, ph) = EntryPictures.CropOf(360, 640, f);
        Assert.False(EntryPictures.IsLandscape(360, 640));
        Assert.Equal((0.0, cy, 360.0, ph), (x, y, w, h));
    }

    [Fact] public void A_landscape_panel_without_a_face_is_a_centre_crop_of_the_right_size()
    {
        var still = Rgb.Blank(640, 360);
        var p = EntryPictures.Panel(still, null);
        Assert.Equal((EntryPictures.PanelW, EntryPictures.PanelH), (p.W, p.H));
        var face = new FaceDet(0, 360 * 0.3f, 640, 360 * 0.2f, 0, []);   // the no-face stand-in spans the width: centred
        var (x, _, w, _) = EntryPictures.Window(640, 360, face);
        Assert.Equal(320, x + w / 2, 3);
    }

    [Fact] public void A_landscape_panel_keeps_a_face_in_the_middle_of_the_output()
    {
        var still = Rgb.Blank(640, 360);
        for (int yy = 100; yy < 200; yy++) for (int xx = 400; xx < 460; xx++) { int i = (yy * 640 + xx) * 3; still.Data[i] = 255; still.Data[i + 1] = 255; still.Data[i + 2] = 255; }
        var p = EntryPictures.Panel(still, new FaceDet(400, 100, 60, 100, 0, []));
        int cx = EntryPictures.PanelW / 2, cy = (int)(150.0 / 360 * EntryPictures.PanelH);
        Assert.True(p.Data[(cy * p.W + cx) * 3] > 200);                // the white box (the face) sits at the panel's centre column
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
