using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace IndexNode;

/// <summary>
/// 0.13.160: the GitHub REST calls of the fleet (dispatch the downloader workflow, find the run it made, read its status, cancel it), with the server secret FLEET_GITHUB_TOKEN
/// (actions: write on the workflow's repo). No token: <see cref="Configured"/> is false and the fleet answers "no GitHub token configured". The token is never logged.
/// </summary>
public sealed class FleetGitHub(HttpClient http, Func<string?> token) : IFleetGitHub
{
    public const string TokenEnv = "FLEET_GITHUB_TOKEN";
    const string Api = "https://api.github.com";
    public static FleetGitHub FromEnvironment(HttpClient http) => new(http, () => Environment.GetEnvironmentVariable(TokenEnv));
    public bool Configured => !string.IsNullOrWhiteSpace(token());

    async Task<(int Status, JsonNode? Body)> SendAsync(HttpMethod m, string path, JsonNode? body, CancellationToken ct)
    {
        var t = token(); if (string.IsNullOrWhiteSpace(t)) throw new FleetCallException("no GitHub token configured (server secret " + TokenEnv + ")");
        Redact.Register(t);
        using var req = new HttpRequestMessage(m, Api + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28"); req.Headers.UserAgent.Add(new ProductInfoHeaderValue("indexnode-fleet", "1"));
        if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = text; try { msg = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text; } catch { }
            throw new FleetCallException($"GitHub HTTP {(int)resp.StatusCode}: {(msg.Length > 300 ? msg[..300] : msg)}");
        }
        JsonNode? j = null; if (text.Length > 0) try { j = JsonNode.Parse(text); } catch { }
        return ((int)resp.StatusCode, j);
    }

    public async Task<FleetDispatch> DispatchAsync(FleetWorkflow wf, IReadOnlyDictionary<string, string> inputs, CancellationToken ct)
    {
        var ins = new JsonObject(); foreach (var (k, v) in inputs) ins[k] = v;
        // return_run_details: GitHub answers 200 with the run id (newer API); an older answer is 204 and the tick finds the run by its name
        var (status, j) = await SendAsync(HttpMethod.Post, $"/repos/{wf.Repo}/actions/workflows/{Uri.EscapeDataString(wf.File)}/dispatches", new JsonObject { ["ref"] = wf.Ref, ["inputs"] = ins, ["return_run_details"] = true }, ct);
        long? id = j?["workflow_run_id"]?.GetValue<long>();
        return new FleetDispatch(id, id is { } r ? $"dispatched: run {r}" : $"dispatched (HTTP {status}); the run id follows when GitHub lists it");
    }

    public async Task<long?> FindRunAsync(FleetWorkflow wf, string runName, CancellationToken ct)
    {
        var (_, j) = await SendAsync(HttpMethod.Get, $"/repos/{wf.Repo}/actions/workflows/{Uri.EscapeDataString(wf.File)}/runs?event=workflow_dispatch&per_page=30", null, ct);
        foreach (var r in j?["workflow_runs"]?.AsArray() ?? [])
            if (RunNameMatches(r?["name"]?.GetValue<string>() ?? r?["display_title"]?.GetValue<string>(), runName) || RunNameMatches(r?["display_title"]?.GetValue<string>(), runName)) return r!["id"]!.GetValue<long>();
        return null;
    }

    /// <summary>The workflow's run-name is "fleet &lt;run&gt; ..." so a run is matched by its second word.</summary>
    public static bool RunNameMatches(string? title, string runName) =>
        title != null && title.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } w && w[0] == "fleet" && w[1] == runName;

    public async Task<string> RunStatusAsync(string repo, long runId, CancellationToken ct)
    {
        var (_, j) = await SendAsync(HttpMethod.Get, $"/repos/{repo}/actions/runs/{runId}", null, ct);
        var s = j?["status"]?.GetValue<string>() ?? "unknown"; var c = j?["conclusion"]?.GetValue<string>();
        return c == null ? s : s + "/" + c;
    }

    public async Task<string> CancelAsync(string repo, long runId, CancellationToken ct)
    {
        var (status, _) = await SendAsync(HttpMethod.Post, $"/repos/{repo}/actions/runs/{runId}/cancel", null, ct);
        return $"cancel requested (HTTP {status})";
    }
}
