using System.Net.Http;
using System.Xml.Linq;

namespace IndexNode;

/// <summary>0.13.161: the T4 trigger queues. Each T4 app ddindex-t4-&lt;n&gt; has a KEDA azure-queue rule on the queue of the same name:
/// a message there = the box runs; an empty queue = it stops after the cooldown (about 5 min). Nothing reads the message; it is a flag.
/// Every implementation returns what it did as text for the fleet log.</summary>
public interface IFleetQueue
{
    /// <summary>How many messages the queue holds (peek, up to 32).</summary>
    Task<int> CountAsync(string queue, CancellationToken ct);
    /// <summary>Puts one message that never expires (messagettl=-1).</summary>
    Task<string> AddAsync(string queue, string text, CancellationToken ct);
    /// <summary>Removes every message: get with a visibility timeout, then delete by pop receipt (the SAS has no queue delete/clear). Returns how many went.</summary>
    Task<int> DeleteAllAsync(string queue, CancellationToken ct);
}

/// <summary>Azure Queue REST with an account SAS from a connection string (QueueEndpoint=...;SharedAccessSignature=...). The SAS never reaches a log or an error.</summary>
public sealed class FleetQueue(HttpClient http, string endpoint, string sas) : IFleetQueue
{
    public const string EnvVar = "FLEET_T4_QUEUE_CONN";
    const string ApiVersion = "2021-12-02";

    /// <summary>The client from FLEET_T4_QUEUE_CONN, or null when it is not set or not usable.</summary>
    public static FleetQueue? FromEnvironment(HttpClient http) => Parse(Environment.GetEnvironmentVariable(EnvVar)) is { } p ? new FleetQueue(http, p.Endpoint, p.Sas) : null;

    public static (string Endpoint, string Sas)? Parse(string? conn)
    {
        if (string.IsNullOrWhiteSpace(conn)) return null;
        string? ep = null, sas = null;
        foreach (var part in conn.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int i = part.IndexOf('='); if (i <= 0) continue;
            var k = part[..i]; var v = part[(i + 1)..];
            if (k.Equals("QueueEndpoint", StringComparison.OrdinalIgnoreCase)) ep = v;
            else if (k.Equals("SharedAccessSignature", StringComparison.OrdinalIgnoreCase)) sas = v.TrimStart('?');
        }
        return ep != null && sas != null ? (ep.TrimEnd('/') + "/", sas) : null;
    }

    string Url(string path, string query) => endpoint + path + "?" + (query.Length > 0 ? query + "&" : "") + sas;

    async Task<string> SendAsync(HttpMethod m, string path, string query, string? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(m, Url(path, query));
        req.Headers.Add("x-ms-version", ApiVersion);
        if (body != null) req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/xml");
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {   // the error code only: never the url (it carries the SAS)
            var code = res.Headers.TryGetValues("x-ms-error-code", out var v) ? v.FirstOrDefault() : null;
            throw new InvalidOperationException($"queue {m} {path}: HTTP {(int)res.StatusCode}{(code != null ? " " + code : "")}");
        }
        return text;
    }

    static IEnumerable<XElement> Messages(string xml) => string.IsNullOrWhiteSpace(xml) ? [] : XDocument.Parse(xml).Root?.Elements("QueueMessage") ?? [];

    public async Task<int> CountAsync(string queue, CancellationToken ct) =>
        Messages(await SendAsync(HttpMethod.Get, queue + "/messages", "peekonly=true&numofmessages=32", null, ct)).Count();

    public async Task<string> AddAsync(string queue, string text, CancellationToken ct)
    {
        var body = "<QueueMessage><MessageText>" + System.Security.SecurityElement.Escape(text) + "</MessageText></QueueMessage>";
        var xml = await SendAsync(HttpMethod.Post, queue + "/messages", "messagettl=-1", body, ct);
        var id = Messages(xml).FirstOrDefault()?.Element("MessageId")?.Value;
        return "added" + (id != null ? " " + id : "");
    }

    public async Task<int> DeleteAllAsync(string queue, CancellationToken ct)
    {
        int n = 0;
        for (int round = 0; round < 10; round++)
        {
            var got = Messages(await SendAsync(HttpMethod.Get, queue + "/messages", "numofmessages=32&visibilitytimeout=60", null, ct)).ToList();
            if (got.Count == 0) break;
            foreach (var m in got)
            {
                var id = m.Element("MessageId")?.Value; var pop = m.Element("PopReceipt")?.Value;
                if (id == null || pop == null) continue;
                await SendAsync(HttpMethod.Delete, queue + "/messages/" + id, "popreceipt=" + Uri.EscapeDataString(pop), null, ct); n++;
            }
        }
        return n;
    }
}
