using Xunit;

namespace IndexNode.Tests;

/// <summary>0.13.115 (owner 2026-11-30: keep a list of the table's fields): docs/media-table.md names every query field the code writes.</summary>
public class MediaTableDocTests
{
    static string Doc()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "docs", "media-table.md"))) return File.ReadAllText(Path.Combine(d.FullName, "docs", "media-table.md"));
        throw new FileNotFoundException("indexnode/docs/media-table.md");
    }

    [Fact]
    public void Every_query_field_and_section_is_in_the_registry()
    {
        var doc = Doc();
        var missing = MediaRecords.FlatNames.SelectMany(kv => kv.Value.Select(f => "`" + f + "`").Append("`s_" + kv.Key + "`")).Where(f => !doc.Contains(f, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "docs/media-table.md does not name: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_member_source_and_takedown_field_is_in_the_registry()
    {
        var doc = Doc();
        var missing = SourceTable.MemberFields.Concat(SourceTable.SourceFields).Concat(SourceTable.UploadFields).Concat(Entry.UploadFields).Distinct().Where(f => !doc.Contains("`" + f + "`", StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "docs/media-table.md does not name: " + string.Join(", ", missing));
        Assert.Contains("member-<sourceId>", doc); Assert.Contains("`source`", doc);
    }
}
