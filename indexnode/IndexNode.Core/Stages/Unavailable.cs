using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IndexNode;

/// <summary>
/// 0.13.156: "no longer available" as a status of its own (owner 2026-12-06). Where an upload is found unavailable (the listing's availability, a sample or download failure, the availability sweep, a member gone from
/// two full listings) the member rows of its sources and its upload row get unavailableAt / unavailableReason / unavailableFrom, and its waiting queue entries are closed with the final error "unavailable: reason".
/// </summary>
public static class Unavailable
{
    public const string Prefix = "unavailable: ";
    public const string FromListing = "listing", FromSample = "sample", FromDownload = "download", FromSweep = "sweep", FromGone = "gone-from-listing";

    static readonly Regex[] Dead =
    [
        new(@"(?i)Video unavailable"),
        new(@"(?i)Private video"),
        new(@"(?i)has been removed|been terminated|no longer available|account associated with this video"),
        new(@"(?i)This video is not available"),
        new(@"(?i)Video has been removed|copyright claim"),
    ];

    /// <summary>True for a yt-dlp error that says the video is gone (unavailable, private, removed, terminated); not for age, members-only or country blocks.</summary>
    public static bool IsDeadError(string? error) => !string.IsNullOrEmpty(error) && Dead.Any(r => r.IsMatch(error));

    /// <summary>The reason an entry's error records, or null when it is not an unavailability: "unavailable: r" (the closed form), "classify: unavailable r" (turned down by the listing's availability), or yt-dlp's own line.</summary>
    public static string? ReasonOf(string? error)
    {
        if (string.IsNullOrEmpty(error)) return null;
        if (error.StartsWith(Prefix, StringComparison.Ordinal)) return error[Prefix.Length..].Trim();
        if (error.StartsWith("classify: unavailable", StringComparison.Ordinal)) return error["classify: unavailable".Length..].Trim() is { Length: > 0 } r ? r : "unavailable";
        return IsDeadError(error) ? Clip(error) : null;
    }

    public static string Clip(string s) { s = s.Trim(); return s.Length > 300 ? s[..300] : s; }

    /// <summary>The closed form of a queue entry's error.</summary>
    public static string Error(string reason) => Clip(Prefix + reason);

    /// <summary>The queue entry says the upload is unavailable (final, with such an error).</summary>
    public static bool Closed(QEntry e) => e.Final && e.State == "failed" && ReasonOf(e.LastError) != null;

    /// <summary>A short name for a reason, for the counts by reason (the line yt-dlp gave differs per video).</summary>
    public static string Kind(string? reason)
    {
        var r = (reason ?? "").ToLowerInvariant();
        if (r.Length == 0) return "unavailable";
        if (r.Contains("private")) return "private";
        if (r.Contains("terminated") || r.Contains("account associated")) return "account terminated";
        if (r.Contains("copyright")) return "copyright";
        if (r.Contains("deleted") || r.Contains("removed")) return "removed";
        if (r.Contains("gone from") || r.Contains("missing from")) return "gone from listing";
        return "unavailable";
    }

    /// <summary>The upload is, by the queue's entries, known unavailable: a final failed entry whose error is one, and nothing finished for it.</summary>
    public static string? QueueReason(QSubject? d)
    {
        if (d == null) return null;
        foreach (var e in d.Entries.Values) if (e.State == "failed" && ReasonOf(e.LastError) is { } r) return r;
        return null;
    }

    /// <summary>The properties a detection writes on a member row or an upload row.</summary>
    public static JsonObject Props(string reason, string from, string at) => new() { ["unavailableAt"] = at, ["unavailableReason"] = Clip(reason), ["unavailableFrom"] = from };

    /// <summary>The properties that clear it (a merge cannot drop a property: the empty string is "available").</summary>
    public static JsonObject Cleared(string at) => new() { ["unavailableAt"] = "", ["unavailableReason"] = "", ["unavailableFrom"] = "", ["availableAgainAt"] = at };

    /// <summary>Counts by reason kind, printed "3 private, 2 removed".</summary>
    public static string Text(IEnumerable<KeyValuePair<string, int>> byKind) => string.Join(", ", byKind.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Value} {k.Key}"));
}
