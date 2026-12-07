namespace IndexNode;

/// <summary>0.13.155: store-op limits set in control.json (index/control.json "storageLimits", or per node). Every field is optional; a set field replaces the node's config value while the node runs.</summary>
public sealed class StorageLimitsControl
{
    /// <summary>The node-wide per-minute cap (split evenly over its lanes).</summary>
    public int? MaxPerMin { get; set; }
    public int? MaxPerMinPerLane { get; set; }
    /// <summary>When the cap is set here and this is not, the warning goes back to 75% of the cap.</summary>
    public int? WarnPerMin { get; set; }
    public int? MaxPerStep { get; set; }
    public int? MaxFailuresPerMin { get; set; }
    /// <summary>Per-stage step limits, e.g. { "actors": 600 } (as config storage.step.&lt;stage&gt;).</summary>
    public Dictionary<string, int>? Steps { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Empty => MaxPerMin == null && MaxPerMinPerLane == null && WarnPerMin == null && MaxPerStep == null && MaxFailuresPerMin == null && (Steps == null || Steps.Count == 0);
}
