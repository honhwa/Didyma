using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>
/// One typed conversation with a Gemini text model: streamed turns and pictures, with function calling.
/// Each call resends the whole history to <c>streamGenerateContent</c>, since the REST API keeps no
/// session state. Not thread-safe across concurrent calls: <see cref="SendAsync"/> runs one at a time.
/// </summary>
public sealed class TextChat
{
    private const int MaxToolRounds = 8;

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly Func<string> _model;
    private readonly Func<string> _systemInstruction;
    private readonly Func<JArray> _tools;
    private readonly Func<string, JObject, CancellationToken, Task<JObject>> _invokeTool;
    private readonly List<JObject> _history = new();
    private int _answering;

    /// <param name="apiKey">Sent only in the <c>x-goog-api-key</c> header; never logged or put in a URI.</param>
    /// <param name="model">The model id, read on every call; <c>models/</c> is stripped if present.</param>
    /// <param name="systemInstruction">Read on every call.</param>
    /// <param name="tools">The <c>functionDeclarations</c>, read on every call.</param>
    /// <param name="invokeTool">Runs one tool call by name and arguments; its result becomes a functionResponse.</param>
    public TextChat(HttpClient http, string apiKey, Func<string> model, Func<string> systemInstruction, Func<JArray> tools, Func<string, JObject, CancellationToken, Task<JObject>> invokeTool)
    {
        _http = http;
        _apiKey = apiKey;
        _model = model;
        _systemInstruction = systemInstruction;
        _tools = tools;
        _invokeTool = invokeTool;
    }

    /// <summary>Appends context turns (such as the Live conversation's transcript) before any new user text.</summary>
    public void AddContext(IReadOnlyList<ContextTurn> turns)
    {
        foreach (var turn in turns) _history.Add(new JObject { ["role"] = turn.Role, ["parts"] = Parts(turn.Text, turn.Image, turn.ImageMime) });
    }

    /// <summary>Forgets the conversation so far.</summary>
    public void Clear() => _history.Clear();

    /// <summary>
    /// Sends the user's text and pictures, streaming the model's text deltas through <paramref name="onText"/>
    /// as they arrive, and running tool calls until the model answers or 8 rounds are used up.
    /// </summary>
    /// <exception cref="InvalidOperationException">A previous call has not finished yet.</exception>
    /// <exception cref="GeminiException">Gemini answered with an error, or it could not be reached.</exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled. The user turn stays in the history; a model turn in progress is dropped.
    /// </exception>
    public async Task SendAsync(string text, IReadOnlyList<(byte[] Data, string Mime)> images, Action<string> onText, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _answering, 1, 0) != 0) throw new InvalidOperationException("A message is already being answered");
        try
        {
            var userParts = new JArray();
            if (!string.IsNullOrEmpty(text)) userParts.Add(new JObject { ["text"] = text });
            foreach (var (data, mime) in images ?? Array.Empty<(byte[], string)>()) userParts.Add(InlineData(data, mime));
            _history.Add(new JObject { ["role"] = "user", ["parts"] = userParts });

            for (var round = 0; ; round++)
            {
                var modelContent = await StreamOnceAsync(onText, ct).ConfigureAwait(false);
                var calls = FunctionCalls(modelContent);
                if (calls.Count == 0)
                {
                    _history.Add(modelContent);
                    return;
                }

                if (round >= MaxToolRounds)
                {
                    onText("Stopped after 8 tool steps.");
                    return;
                }

                // Built locally and appended only once every call answered: an exception (including cancellation)
                // partway through must not leave this round's functionCall dangling in history without its answer.
                var responseParts = new JArray();
                foreach (var call in calls)
                {
                    var result = await _invokeTool(call.Name, call.Args, ct).ConfigureAwait(false);
                    var functionResponse = new JObject { ["name"] = call.Name, ["response"] = result };
                    if (call.Id is not null) functionResponse["id"] = call.Id;
                    responseParts.Add(new JObject { ["functionResponse"] = functionResponse });
                }

                _history.Add(modelContent);
                _history.Add(new JObject { ["role"] = "user", ["parts"] = responseParts });
            }
        }
        finally
        {
            Interlocked.Exchange(ref _answering, 0);
        }
    }

    /// <summary>One streamGenerateContent call: streams text deltas, and returns the model's content with every part as received.</summary>
    private async Task<JObject> StreamOnceAsync(Action<string> onText, CancellationToken ct)
    {
        var model = _model();
        if (model.StartsWith("models/", StringComparison.Ordinal)) model = model.Substring("models/".Length);

        var body = new JObject
        {
            ["systemInstruction"] = new JObject { ["parts"] = new JArray(new JObject { ["text"] = _systemInstruction() }) },
            ["contents"] = new JArray(_history),
            ["tools"] = new JArray(new JObject { ["functionDeclarations"] = _tools() }),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{model}:streamGenerateContent?alt=sse")
        {
            Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", _apiKey);

        using var response = await GeminiHttp.SendAsync(_http, request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw GeminiError.FromResponse((int)response.StatusCode, GeminiHttp.Scrub(errorBody, _apiKey));
        }

        var parts = new JArray();
        string? blockReason = null;
        string? finishReason = null;
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using (stream)
        using (ct.Register(() => stream.Dispose()))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync().ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line.Substring("data:".Length).Trim();
                if (payload.Length == 0) continue;

                JObject chunk;
                try
                {
                    chunk = JObject.Parse(payload);
                }
                catch (JsonException)
                {
                    throw new GeminiException("Gemini sent an unreadable answer");
                }

                if ((string?)chunk["promptFeedback"]?["blockReason"] is { } block) blockReason = block;
                var candidate = (chunk["candidates"] as JArray)?.FirstOrDefault() as JObject;
                if ((string?)candidate?["finishReason"] is { } finish) finishReason = finish;

                var candidateParts = (candidate?["content"] as JObject)?["parts"] as JArray;
                if (candidateParts is null) continue;

                foreach (var part in candidateParts.OfType<JObject>())
                {
                    parts.Add(part);
                    if ((string?)part["text"] is { } delta && (bool?)part["thought"] != true) onText(delta);
                }
            }
        }

        // No parts at all: a prompt-level block, a candidate finished (SAFETY, RECITATION, ...) without
        // producing content, or some other empty answer. Nothing to show the user and nothing to keep in history.
        if (parts.Count == 0) throw new GeminiException("Gemini did not answer: " + (blockReason ?? finishReason ?? "no content"));

        return new JObject { ["role"] = "model", ["parts"] = parts };
    }

    private static IReadOnlyList<(string? Id, string Name, JObject Args)> FunctionCalls(JObject modelContent) =>
        (modelContent["parts"] as JArray ?? new JArray()).OfType<JObject>()
            .Where(part => part["functionCall"] is JObject)
            .Select(part => (JObject)part["functionCall"]!)
            .Select(call => ((string?)call["id"], (string?)call["name"] ?? "", call["args"] as JObject ?? new JObject()))
            .ToList();

    private static JArray Parts(string text, byte[]? image, string? imageMime)
    {
        var parts = new JArray();
        if (!string.IsNullOrEmpty(text)) parts.Add(new JObject { ["text"] = text });
        if (image is not null) parts.Add(InlineData(image, imageMime ?? ""));
        return parts;
    }

    private static JObject InlineData(byte[] data, string mime) =>
        new() { ["inlineData"] = new JObject { ["mimeType"] = mime, ["data"] = Convert.ToBase64String(data) } };
}
