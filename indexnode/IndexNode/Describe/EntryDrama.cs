namespace IndexNode;

/// <summary>
/// 0.13.174 (owner, 2026-12-10: "The entry belongs to the drama group, whichever upload was described"): the drama key of a described upload.
/// An upload in a group: the group's id (the described upload's own row is written too). An upload in no group: its own id.
/// The canonical never blocks writing finished work: it only says which upload to describe when none has been (<see cref="ShouldDescribe"/>),
/// and wins when two described uploads fall in one group (<see cref="Winners"/>). No Chinese-audio copy is no reason to refuse.
/// The groups must load: <see cref="LoadAsync"/> throws rather than fall back to keying per upload.
/// </summary>
public static class EntryDrama
{
    public sealed record Decision(string DramaKey, string? Group, string? Canonical, string Why);

    public static Decision For(GroupSet groups, string upload)
    {
        var g = groups.Groups.FirstOrDefault(x => x.Members.Any(m => m.Upload == upload));
        if (g == null) return new(upload, null, null, "in no drama group: keyed by the upload");
        return new(g.Id, g.Id, g.Canonical, g.Canonical == upload ? $"canonical of group {g.Id} ({g.Members.Count} upload(s))"
            : $"group {g.Id} ({g.Members.Count} upload(s); canonical {g.Canonical ?? "none: " + (g.CanonicalWhy ?? "none elected")}): the described upload's entry is the group's");
    }

    /// <summary>Whether to describe this upload when none of its group has been: false only when the group has a canonical and it is another upload.</summary>
    public static bool ShouldDescribe(GroupSet groups, string upload, out string why)
    {
        var d = For(groups, upload);
        if (d.Canonical != null && d.Canonical != upload) { why = $"group {d.Group}'s canonical is {d.Canonical}: that upload is the one to describe"; return false; }
        why = d.Why; return true;
    }

    /// <summary>
    /// One writer per group among described uploads: the canonical when it is among them, else the most screen time of matched faces, then the id.
    /// Returns, for every loser, the winner of its group.
    /// </summary>
    public static Dictionary<string, string> Winners(GroupSet groups, IReadOnlyDictionary<string, double> described)
    {
        var lose = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var grp in described.Keys.GroupBy(u => For(groups, u).DramaKey).Where(x => x.Count() > 1))
        {
            var canon = For(groups, grp.First()).Canonical;
            var win = grp.Contains(canon ?? "\0") ? canon! : grp.OrderByDescending(u => described[u]).ThenBy(u => u, StringComparer.Ordinal).First();
            foreach (var u in grp) if (u != win) lose[u] = win;
        }
        return lose;
    }

    /// <summary>The groups of the search head (one head read, one groups read). Throws when they cannot be loaded: never key per upload instead.</summary>
    public static async Task<GroupSet> LoadAsync(IStore store, Paths paths, CancellationToken ct)
    {
        var hc = await store.GetAsync(SearchData.HeadName(paths), ct) ?? throw new InvalidOperationException("drama groups: no search head in the store; refusing to key entries per upload");
        return await GroupStore.LoadAsync(store, paths, SearchData.ParseHead(hc.Data), ct) ?? throw new InvalidOperationException("drama groups: no groups file for the search head's version; refusing to key entries per upload");
    }
}
