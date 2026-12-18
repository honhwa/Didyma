using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Didyma.Core.Tests.Assistant;

/// <summary>Records every request made through it and answers with responses queued in advance.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<Task<HttpResponseMessage>>> _responses = new();

    public List<CapturedRequest> Requests { get; } = new();

    /// <summary>One request this handler received: method, URI, headers (first value each) and body.</summary>
    public sealed record CapturedRequest(string Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body);

    public void Enqueue(Func<Task<HttpResponseMessage>> response) => _responses.Enqueue(response);

    public void Enqueue(HttpResponseMessage response) => _responses.Enqueue(() => Task.FromResult(response));

    /// <summary>An SSE response body: one <c>data: </c> line per chunk, as <c>streamGenerateContent?alt=sse</c> answers.</summary>
    public static HttpResponseMessage Sse(params string[] chunks) =>
        new(HttpStatusCode.OK) { Content = new StringContent(string.Concat(chunks.Select(c => "data: " + c + "\n\n")), Encoding.UTF8, "text/event-stream") };

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
        Requests.Add(new CapturedRequest(request.Method.Method, request.RequestUri!, request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)), body));
        if (_responses.Count == 0) throw new InvalidOperationException("FakeHandler has no response queued for " + request.RequestUri);
        return await _responses.Dequeue()().ConfigureAwait(false);
    }
}
