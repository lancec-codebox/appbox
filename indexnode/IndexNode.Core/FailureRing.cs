using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 2026-12-16 (check server): the last <see cref="Capacity"/> failures of this process, in memory, and a count per kind (the exception's type name) since the start. /v1/health shows them
/// (<c>failureRing.recent</c>, <c>failureRing.byKind</c>), so a counter that rose ("scansFailed 1 -> 6") can be explained after the console log's tail has rolled over. Every entry is also one log line
/// prefixed <c>serve: FAILURE</c>, so a grep finds it. The message is redacted (<see cref="Redact.Sas(string?)"/>: sig=, token=, cookies, bearer tokens) BEFORE it is cut to <see cref="MessageChars"/>.
/// </summary>
public sealed class FailureRing
{
    public const int Capacity = 50, MessageChars = 300;

    /// <summary>One failure. <c>Where</c>: "search", "check", "scan", "sync" or the route's name. <c>ScanNo</c>, <c>Batch</c> and <c>Mb</c> only for a scan (Mb: what the scan had read when it failed).</summary>
    public sealed record Entry(DateTimeOffset At, string Where, string Kind, string Message, long? ScanNo = null, int? Batch = null, double? Mb = null)
    {
        public JsonObject ToJson() => new()
        {
            ["at"] = At.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["where"] = Where, ["kind"] = Kind, ["message"] = Message,
            ["scanNo"] = ScanNo, ["batch"] = Batch, ["mb"] = Mb is { } m ? Math.Round(m, 1) : null,
        };
    }

    /// <summary>The process's ring: what the serve's routes and the codes scan record into unless a test gives its own.</summary>
    public static FailureRing Shared { get; } = new();

    readonly object gate = new();
    readonly Queue<Entry> recent = new();
    readonly SortedDictionary<string, long> byKind = new(StringComparer.Ordinal);
    long total;
    /// <summary>Tests: the clock of the entries.</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    /// <summary>Where the FAILURE lines go (default: <see cref="Log.Info"/>).</summary>
    public Action<string> Sink { get; init; } = Log.Info;

    public long Total { get { lock (gate) return total; } }

    /// <summary>The exception's type name and (redacted, cut) message.</summary>
    public Entry Record(string where, Exception e, long? scanNo = null, int? batch = null, long? bytes = null) =>
        Record(where, e.GetType().Name, e.Message, scanNo, batch, bytes);

    public Entry Record(string where, string kind, string? message, long? scanNo = null, int? batch = null, long? bytes = null)
    {
        var msg = Clean(message);
        var en = new Entry(Clock(), where, kind, msg, scanNo, batch, bytes is { } b ? b / 1048576.0 : null);
        lock (gate)
        {
            recent.Enqueue(en); while (recent.Count > Capacity) recent.Dequeue();
            byKind[kind] = byKind.GetValueOrDefault(kind) + 1; total++;
        }
        // one line, never throws (a failing log must not turn one failure into two)
        try { Sink($"serve: FAILURE at={en.At:HH:mm:ss}Z where={where} kind={kind}{(scanNo != null ? " scan=" + scanNo : "")}{(batch != null ? " batch=" + batch : "")}{(en.Mb != null ? " mb=" + en.Mb.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "")} msg={msg}"); } catch { }
        return en;
    }

    /// <summary>Secrets out first, then one line, then the first <see cref="MessageChars"/> characters.</summary>
    public static string Clean(string? message)
    {
        var s = Redact.Sas(message).Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= MessageChars ? s : s[..MessageChars];
    }

    public IReadOnlyList<Entry> Recent() { lock (gate) return recent.ToArray(); }
    public IReadOnlyDictionary<string, long> ByKind() { lock (gate) return new SortedDictionary<string, long>(byKind, StringComparer.Ordinal); }

    /// <summary>{ total, recent: [newest first], byKind: { kind: count } }.</summary>
    public JsonObject ToJson()
    {
        Entry[] r; KeyValuePair<string, long>[] k; long t;
        lock (gate) { r = recent.ToArray(); k = byKind.ToArray(); t = total; }
        var ja = new JsonArray(); for (int i = r.Length - 1; i >= 0; i--) ja.Add(r[i].ToJson());
        var jk = new JsonObject(); foreach (var kv in k) jk[kv.Key] = kv.Value;
        return new JsonObject { ["total"] = t, ["capacity"] = Capacity, ["recent"] = ja, ["byKind"] = jk };
    }
}
