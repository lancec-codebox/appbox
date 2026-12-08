using System.Text.Json;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.158 (owner 2026-12-06: "Starting the processing nodes should be something I can do from the mobile app ... run and drain, and maybe an ellipsis menu for an actual abort"):
/// index/jobs/fleet.json: the fleet settings (one place) and what was last asked of each controllable node. Written only by the check server (`serve --download-service`).
/// </summary>
public sealed class FleetFile
{
    public int V { get; set; } = 1;
    public FleetSettings Settings { get; set; } = new();
    /// <summary>Node name (a T4 app name, or dl-&lt;run&gt;-&lt;k&gt;) to its intent.</summary>
    public Dictionary<string, FleetIntent> Nodes { get; set; } = new(StringComparer.Ordinal);
    public string? ChangedAt { get; set; }
    public string? ChangedBy { get; set; }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Protocol.Json);
    public static FleetFile Parse(byte[]? b)
    {
        var f = b == null || b.Length == 0 ? new FleetFile() : JsonSerializer.Deserialize<FleetFile>(b, Protocol.Json) ?? new FleetFile();
        f.Settings ??= new(); f.Nodes = new Dictionary<string, FleetIntent>(f.Nodes ?? new(), StringComparer.Ordinal);
        return f;
    }
}

public sealed class FleetSettings
{
    /// <summary>"latest" or x.y.z: the IndexNode release a node pulls when it starts.</summary>
    public string Version { get; set; } = "latest";
    public int DownloadersPerRunner { get; set; } = 4;
    /// <summary>on | off: whether downloaders run listings (the refresh stage).</summary>
    public string Listing { get; set; } = "on";
    /// <summary>List operations allowed per downloader run; 0 = none.</summary>
    public int ListAllowance { get; set; } = 0;
    /// <summary>0.13.162: the check server's public URL, passed to downloader runs as check_url (the workflow default is only a fallback).</summary>
    public string CheckUrl { get; set; } = DefaultCheckUrl;
    public const string DefaultCheckUrl = "https://ddindex-check-westus2.greenriver-79c5437e.westus2.azurecontainerapps.io";
    /// <summary>0.13.163: minutes after its Since that a stopped dl- row leaves fleet.json.</summary>
    public int DlRemoveMinutes { get; set; } = 10;
    /// <summary>0.13.163: minutes after which a dry-dispatched dl- row becomes stopped ("dry: nothing was started").</summary>
    public int DlDryStopMinutes { get; set; } = 2;
    /// <summary>0.13.163: minutes a non-dry dl- row waits for its GitHub run to be found before it is stopped.</summary>
    public int DlNoRunMinutes { get; set; } = 10;
    /// <summary>Dry mode: actions are logged and the intent kept, and no Azure or GitHub call is made. On until the owner turns it off.</summary>
    public bool Dry { get; set; } = true;
    public string? Subscription { get; set; }
    public string ResourceGroup { get; set; } = "ddindex";
    /// <summary>Active GPU revisions one container apps environment holds (the T4 quota); default 5.</summary>
    public Dictionary<string, int>? EnvQuota { get; set; }
    public int DefaultEnvQuota { get; set; } = 5;
    /// <summary>The T4 container apps the fleet controls.</summary>
    public List<FleetApp> Apps { get; set; } = Enumerable.Range(1, 8).Select(i => new FleetApp { Name = $"ddindex-t4-{i}", Node = $"t4-{i}", Env = i <= 4 ? "ddindex-gpu-env" : "ddindex-gpu-env2" }).ToList();
    /// <summary>The downloader workflow (phase 2): owner/repo, workflow file, ref.</summary>
    public FleetWorkflow? Workflow { get; set; } = new();

    /// <summary>The T4s' config.json StorageBreaker (mkt4.py's, 2026-12-06), passed to each new revision as INDEXNODE_BREAKER_JSON. The owner raises these limits rather than lowering load.</summary>
    public System.Text.Json.Nodes.JsonObject T4Breaker { get; set; } = DefaultBreaker();
    public static System.Text.Json.Nodes.JsonObject DefaultBreaker() => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("""{"MaxPerMinPerLane": 1000, "Lanes": 2, "MaxPerMin": 1000, "WarnPerMin": 800, "MaxPerStep": 400, "MaxFailuresPerMin": 100, "Cooldown": "00:05:00", "StepLimits": {"actors-index": 250, "search-index": 400, "process": 150, "availability": 12000, "check": 80, "search": 1000, "download": 60, "sample": 40, "describe": 80, "translate": 80, "actors": 600, "group": 500, "process:frames": 80, "process:sscd": 60, "process:centers": 50, "process:thumbs": 60, "process:transcribe": 60, "process:ocrsubs": 60, "process:cast": 60, "process:sync": 60, "process:describe": 40, "process:translate": 40}}""")!;

    public int QuotaOf(string env) => EnvQuota != null && EnvQuota.TryGetValue(env, out var q) ? q : DefaultEnvQuota;
}

public sealed class FleetApp
{
    public string Name { get; set; } = "";
    public string Env { get; set; } = "";
    /// <summary>The node name it registers as; null = the app name.</summary>
    public string? Node { get; set; }
    public string NodeName => string.IsNullOrEmpty(Node) ? Name : Node;
}

public sealed class FleetWorkflow
{
    public string Repo { get; set; } = "ref12labs/webbox";
    public string File { get; set; } = "fleet-downloaders.yml";
    public string Ref { get; set; } = "main";
    /// <summary>Hours a runner keeps its nodes (each stops 25 minutes before the ~5 h 50 min limit, whatever this says).</summary>
    public double Hours { get; set; } = 5.4;
    /// <summary>Extra node arguments for a test (e.g. "--stages sample --max-jobs 3"); empty in production.</summary>
    public string? TestArgs { get; set; }
}

public sealed class FleetIntent
{
    /// <summary>run | drain | stopped</summary>
    public string Want { get; set; } = "stopped";
    public string? Since { get; set; }
    public string? By { get; set; }
    /// <summary>The version the node was last started at (the settings' version then).</summary>
    public string? Version { get; set; }
    /// <summary>Downloaders: the GitHub run that hosts the node.</summary>
    public long? RunId { get; set; }
    /// <summary>0.13.160: the fleet's own name of that run (dl-&lt;run&gt;-&lt;k&gt;): the run is found by it until GitHub's run id is known.</summary>
    public string? Run { get; set; }
    public string? Note { get; set; }
}

/// <summary>One row of GET /v1/fleet.</summary>
public sealed class FleetRow
{
    public string Name { get; set; } = "";
    /// <summary>processing | downloader | service</summary>
    public string Kind { get; set; } = "processing";
    /// <summary>stopped | starting | running | draining | aborting | offline (a node the fleet does not start; 0.13.168: also a downloader wanted running that reported after its start and no longer does)</summary>
    public string State { get; set; } = "stopped";
    public bool Controllable { get; set; }
    public string? Version { get; set; }
    public int Jobs { get; set; }
    public List<string>? Running { get; set; }
    public string? LastSeen { get; set; }
    public string? Want { get; set; }
    public string? Since { get; set; }
    public string? Env { get; set; }
    public string? Revision { get; set; }
    /// <summary>0.13.161: T4: messages in the app's trigger queue (null when not read: dry mode or no queue).</summary>
    public int? Messages { get; set; }
    public string? Note { get; set; }
}

/// <summary>One line of the fleet log.</summary>
public sealed class FleetLogEntry
{
    public string At { get; set; } = "";
    public string? By { get; set; }
    public string? Node { get; set; }
    public string Action { get; set; } = "";
    /// <summary>The outside call (ARM / GitHub: method and path), when there was one.</summary>
    public string? Call { get; set; }
    public bool Ok { get; set; } = true;
    public bool Dry { get; set; }
    public string? Result { get; set; }
}

/// <summary>A container app as the fleet needs it.</summary>
public sealed record ArmRevision(string Name, bool Active, int Replicas, string? RunningState, string? Created);
public sealed record ArmApp(string Name, string? Env, string? LatestRevision, string? Version, IReadOnlyList<ArmRevision> Revisions)
{
    public IEnumerable<ArmRevision> ActiveRevisions => Revisions.Where(r => r.Active);
}

/// <summary>The Azure Resource Manager calls the fleet makes (Microsoft.App container apps). Every implementation returns what it did as text for the log.</summary>
public interface IFleetArm
{
    Task<ArmApp> GetAppAsync(string app, CancellationToken ct);
    Task<string> ActivateAsync(string app, string revision, CancellationToken ct);
    Task<string> DeactivateAsync(string app, string revision, CancellationToken ct);
    /// <summary>Sets INDEXNODE_VERSION in the app's template: a new revision.</summary>
    Task<string> SetVersionAsync(string app, string version, string breakerJson, CancellationToken ct);
}

/// <summary>0.13.160: what a workflow dispatch answered: the run id when GitHub returned it (return_run_details), else null (the tick finds it by its run name).</summary>
public sealed record FleetDispatch(long? RunId, string Message);

/// <summary>The GitHub calls (0.13.160: dispatch, find and cancel the downloader workflow's runs). Only runs the fleet dispatched are ever looked up or cancelled.</summary>
public interface IFleetGitHub
{
    bool Configured { get; }
    Task<FleetDispatch> DispatchAsync(FleetWorkflow wf, IReadOnlyDictionary<string, string> inputs, CancellationToken ct);
    /// <summary>The id of the workflow_dispatch run whose title carries this run name (the workflow's run-name is "fleet &lt;run&gt;"), or null when not listed yet.</summary>
    Task<long?> FindRunAsync(FleetWorkflow wf, string runName, CancellationToken ct);
    /// <summary>A run's status and conclusion ("queued", "in_progress", "completed/success", ...).</summary>
    Task<string> RunStatusAsync(string repo, long runId, CancellationToken ct);
    Task<string> CancelAsync(string repo, long runId, CancellationToken ct);
}

/// <summary>An outside call failed; Message is what the log says.</summary>
public sealed class FleetCallException(string message) : Exception(message);
