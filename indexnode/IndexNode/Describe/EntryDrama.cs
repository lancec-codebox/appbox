namespace IndexNode;

/// <summary>
/// 0.13.174 (owner, 2026-12-10: "One drama, one entry: write only the group's canonical upload, keyed by the drama group, and duplicates get no entry of their own"):
/// which upload writes a drama's entry. An upload in a group with a canonical: only the canonical writes, under the group's id as the drama key; the others are reported and skipped.
/// A group with no canonical (dub-only, mixed cuts): no entry. An upload in no group (groups not built yet): its own drama key (the upload id), as before.
/// </summary>
public static class EntryDrama
{
    public sealed record Decision(bool Write, string DramaKey, string? Group, string? Canonical, string Why);

    public static Decision For(GroupSet? groups, string upload)
    {
        var g = groups?.Groups.FirstOrDefault(x => x.Members.Any(m => m.Upload == upload));
        if (g == null) return new(true, upload, null, null, "in no drama group: keyed by the upload");
        if (g.Canonical == null) return new(false, g.Id, g.Id, null, $"group {g.Id} has no canonical ({g.CanonicalWhy ?? "none elected"}): no entry");
        if (g.Canonical != upload) return new(false, g.Id, g.Id, g.Canonical, $"duplicate: group {g.Id}'s canonical is {g.Canonical}, which writes the entry");
        return new(true, g.Id, g.Id, upload, $"canonical of group {g.Id} ({g.Members.Count} upload(s))");
    }

    /// <summary>The groups of the search head (one head read, one groups read); null when there is no head or no groups.</summary>
    public static async Task<GroupSet?> LoadAsync(IStore store, Paths paths, CancellationToken ct)
    {
        try { if (await store.GetAsync(SearchData.HeadName(paths), ct) is { } hc) return await GroupStore.LoadAsync(store, paths, SearchData.ParseHead(hc.Data), ct); }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException) { }
        return null;
    }
}
