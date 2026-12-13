namespace IndexNode;

/// <summary>`jobs redo`: reopen DONE entries of one stage so the live run does them again. One `retry` line per id (what `jobs retry` appends for a failed entry), carrying the optional priority and reason. It appends to the queue log only: no line is rewritten, no queue file deleted, no other stage's entry touched.</summary>
public static class Redo
{
    public sealed record Result(List<string> Reopened, List<string> Refused, List<string> Lines);

    public static async Task<Result> RunAsync(JobQueue q, string stage, IReadOnlyList<string> ids, int? priority, string? why, bool dry, string at, CancellationToken ct)
    {
        var reopened = new List<string>(); var refused = new List<string>(); var info = new List<string>(); var lines = new List<QLine>();
        foreach (var id in ids.Distinct())
        {
            var e = q.Read(st => st.Entry(id, stage));
            if (e == null) { refused.Add(id); info.Add($"refused {stage}/{id}: no {stage} entry on the queue"); continue; }
            if (e.State != "done") { refused.Add(id); info.Add($"refused {stage}/{id}: its {stage} entry is {e.State}, not done{(e.State == "failed" ? " (use jobs retry)" : e.State is "pending" or "claimed" ? " (it will run on its own)" : "")}"); continue; }
            lines.Add(new QLine { T = "retry", S = id, Stage = stage, Due = at, At = at, Pri = priority, Why = why == null ? "jobs redo" : "jobs redo: " + why });   // one line per id: priority and reason ride on it
            reopened.Add(id); info.Add($"{(dry ? "would reopen" : "reopened")} {stage}/{id}{(priority != null ? " at priority " + priority : "")}{(why != null ? " (" + why + ")" : "")}");
        }
        if (lines.Count > 0 && !dry) await q.AppendLinesAsync(lines, ct);
        return new Result(reopened, refused, info);
    }
}
