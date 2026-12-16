namespace IndexNode;

/// <summary>
/// 2026-12-16: the counts of a source's waiting members without a table scan and without a queue entry per member. A member with no subject in the full queue IS waiting (TableWalk.StateOf), so what waits
/// comes from the member rows, not from queue subjects:
/// <list type="bullet">
/// <item><b>exact</b>: the source's member rows are in memory (the walk or a listing read them, <c>memberCache</c>): every member not gone and not marked unavailable, with no subject in any queue, by its length
/// (waiting: at least <see cref="SourceAdmin.MinMinutes"/> minutes; unknownLength; tooShort). As fresh as the member rows in memory (a listing of the source or a mark drops them and the walk reads them again).</item>
/// <item><b>estimate</b>: the member rows are not in memory: the source row's member count (<c>present</c>, written by its last full listing, read once with the source rows) minus the subjects resident in the queue that record the source.
/// Not split by length (all of it reads "waiting"), and it subtracts the members marked unavailable as of the source's last listing (a later sweep mark is not in it until the next listing). As fresh as the last listing of the source.</item>
/// </list>
/// Resident subjects that wait (a lone ready sample: a retry, an upload added by hand) are counted by the queue as before; these counts are the members that have NO subject, added to them.
/// </summary>
public static class SourceCounts
{
    /// <summary>Members of one source with no subject in either queue: waiting for a sample the walk will take, with no recorded length, or under the length floor. <paramref name="Exact"/>: counted from member rows (else estimated).</summary>
    public sealed record Tally(int Waiting, int UnknownLength, int TooShort, bool Exact)
    {
        public int Total => Waiting + UnknownLength + TooShort;
        public static readonly Tally None = new(0, 0, 0, true);
    }

    /// <summary>Exact: from the member rows; <paramref name="hasSubject"/> says whether either queue has the member.</summary>
    public static Tally FromMembers(IEnumerable<SourceTable.Known> members, Func<string, bool> hasSubject)
    {
        int w = 0, u = 0, s = 0;
        foreach (var k in members)
        {
            if (k.Gone || k.IsUnavailable || hasSubject(k.Id)) continue;
            switch (SourceAccount.WaitingPlace(k.Duration)) { case "unknownLength": u++; break; case "tooShort": s++; break; default: w++; break; }
        }
        return new Tally(w, u, s, true);
    }

    /// <summary>Estimate: the source row's member count less its unavailable members (the row's "unavailable", written by its last listing) less the resident subjects that record the source (never below 0).</summary>
    public static Tally Estimate(int present, int resident, int unavailable = 0) => new(Math.Max(0, present - unavailable - resident), 0, 0, false);
}
