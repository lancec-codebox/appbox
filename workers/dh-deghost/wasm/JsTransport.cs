using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

namespace IndexNode.Wasm;

/// <summary>Azure.Core transport over the JS fetch handler (Azure.Core's own HttpClientTransport builds a SocketsHttpHandler in its static constructor, which wasm has not).</summary>
internal sealed class JsTransport(HttpMessageInvoker invoker) : HttpPipelineTransport
{
    public override Request CreateRequest() => new JsRequest();
    public override void Process(HttpMessage message) => throw new NotSupportedException("sync I/O: the module only runs async");
    public override async ValueTask ProcessAsync(HttpMessage message)
    {
        var rq = (JsRequest)message.Request;
        using var hm = new HttpRequestMessage(new HttpMethod(rq.Method.Method), rq.Uri.ToUri());
        byte[]? body = null;
        if (rq.Content != null) { using var ms = new MemoryStream(); await rq.Content.WriteToAsync(ms, message.CancellationToken); body = ms.ToArray(); hm.Content = new ByteArrayContent(body); }
        foreach (var h in rq.Headers)
            if (!hm.Headers.TryAddWithoutValidation(h.Name, h.Value)) { hm.Content ??= new ByteArrayContent([]); hm.Content.Headers.TryAddWithoutValidation(h.Name, h.Value); }
        var resp = await invoker.SendAsync(hm, message.CancellationToken);
        var data = await resp.Content.ReadAsByteArrayAsync(message.CancellationToken);
        var headers = new List<HttpHeader>();
        foreach (var h in resp.Headers) headers.Add(new HttpHeader(h.Key, string.Join(",", h.Value)));
        foreach (var h in resp.Content.Headers) headers.Add(new HttpHeader(h.Key, string.Join(",", h.Value)));
        message.Response = new JsResponse((int)resp.StatusCode, resp.ReasonPhrase ?? "", headers, data, rq.ClientRequestId);
    }

    private sealed class JsRequest : Request
    {
        private readonly List<HttpHeader> headers = new();
        public override string ClientRequestId { get; set; } = Guid.NewGuid().ToString();
        protected override void AddHeader(string name, string value) => headers.Add(new HttpHeader(name, value));
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            var l = headers.Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            value = l.Count == 0 ? null : string.Join(",", l); return value != null;
        }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            var l = headers.Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            values = l.Count == 0 ? null : l; return values != null;
        }
        protected override bool ContainsHeader(string name) => headers.Any(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));
        protected override bool RemoveHeader(string name) => headers.RemoveAll(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => headers;
        public override void Dispose() { }
    }

    private sealed class JsResponse(int status, string reason, List<HttpHeader> headers, byte[] body, string clientRequestId) : Response
    {
        public override int Status => status;
        public override string ReasonPhrase => reason;
        public override Stream? ContentStream { get; set; } = new MemoryStream(body, writable: false);
        public override string ClientRequestId { get; set; } = clientRequestId;
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Value; return value != null;
        }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            var l = headers.Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
            values = l.Count == 0 ? null : l; return values != null;
        }
        protected override bool ContainsHeader(string name) => headers.Any(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => headers;
        public override void Dispose() { }
    }
}
