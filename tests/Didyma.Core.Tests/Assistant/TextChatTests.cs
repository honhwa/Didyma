using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Assistant.Gemini;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class TextChatTests
{
    private const string ApiKey = "AIzaSyTest+Key/0123456789=";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Streamed_text_arrives_through_onText_in_chunk_order()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse(
            """{"candidates":[{"content":{"parts":[{"text":"Hello "}]}}]}""",
            """{"candidates":[{"content":{"parts":[{"text":"world"}]}}]}"""));
        var chunks = new List<string>();

        await chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), chunks.Add, CancellationToken.None);

        Assert.Equal(new[] { "Hello ", "world" }, chunks);
    }

    [Fact]
    public async Task A_thought_part_is_not_delivered_to_onText()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"thinking...","thought":true},{"text":"Answer"}]}}]}"""));
        var chunks = new List<string>();

        await chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), chunks.Add, CancellationToken.None);

        Assert.Equal(new[] { "Answer" }, chunks);
    }

    [Fact]
    public async Task A_function_call_with_a_thought_signature_is_kept_byte_identical_and_answered_with_its_id()
    {
        var (chat, handler) = NewChat(async (name, args, _) =>
        {
            Assert.Equal("find_objects", name);
            Assert.Equal("FlightLeg", (string?)args["text"]);
            return await Task.FromResult(new JObject { ["count"] = 3 });
        });
        const string functionCallChunk = """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"find_objects","id":"call-1","args":{"text":"FlightLeg"}},"thoughtSignature":"sig-A"}]}}]}""";
        handler.Enqueue(FakeHandler.Sse(functionCallChunk));
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"Found 3 legs."}]}}]}"""));

        await chat.SendAsync("Find FlightLeg", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        var contents = (JArray)JObject.Parse(handler.Requests[1].Body)["contents"]!;
        var modelTurn = (JObject)contents[1];
        Assert.Equal("model", (string?)modelTurn["role"]);
        var originalPart = (JObject)((JArray)JObject.Parse(functionCallChunk)["candidates"]![0]!["content"]!["parts"]!)[0];
        Assert.True(JToken.DeepEquals(modelTurn["parts"]![0], originalPart));

        var responseTurn = (JObject)contents[2];
        Assert.Equal("user", (string?)responseTurn["role"]);
        var functionResponse = (JObject)responseTurn["parts"]![0]!["functionResponse"]!;
        Assert.Equal("call-1", (string?)functionResponse["id"]);
        Assert.Equal("find_objects", (string?)functionResponse["name"]);
        Assert.Equal(3, (int?)functionResponse["response"]?["count"]);
    }

    [Fact]
    public async Task Nine_consecutive_function_call_responses_run_eight_tools_then_stop()
    {
        var invocations = 0;
        var (chat, handler) = NewChat((_, _, _) =>
        {
            Interlocked.Increment(ref invocations);
            return Task.FromResult(new JObject());
        });
        for (var i = 0; i < 9; i++)
        {
            var chunk = new JObject
            {
                ["candidates"] = new JArray(new JObject
                {
                    ["content"] = new JObject
                    {
                        ["parts"] = new JArray(new JObject
                        {
                            ["functionCall"] = new JObject { ["name"] = "find_objects", ["id"] = "call-" + i, ["args"] = new JObject() },
                        }),
                    },
                }),
            };
            handler.Enqueue(FakeHandler.Sse(chunk.ToString(Newtonsoft.Json.Formatting.None)));
        }

        var chunks = new List<string>();
        await chat.SendAsync("Go", Array.Empty<(byte[], string)>(), chunks.Add, CancellationToken.None);

        Assert.Equal(8, invocations);
        Assert.Equal(9, handler.Requests.Count);
        Assert.Equal(new[] { "Stopped after 8 tool steps." }, chunks);
    }

    [Fact]
    public async Task An_image_becomes_an_inlineData_part_with_its_mime_type()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        var image = new byte[] { 1, 2, 3, 4 };

        await chat.SendAsync("What is this?", new[] { (image, "image/png") }, _ => { }, CancellationToken.None);

        var parts = (JArray)((JArray)JObject.Parse(handler.Requests[0].Body)["contents"]!)[0]["parts"]!;
        var inlineData = (JObject)parts.Single(p => p["inlineData"] is not null)["inlineData"]!;
        Assert.Equal("image/png", (string?)inlineData["mimeType"]);
        Assert.Equal(Convert.ToBase64String(image), (string?)inlineData["data"]);
    }

    [Fact]
    public async Task AddContext_turns_come_before_the_new_user_text()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        chat.AddContext(new[] { new ContextTurn("user", "Earlier question"), new ContextTurn("model", "Earlier answer") });

        await chat.SendAsync("New question", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);

        var contents = (JArray)JObject.Parse(handler.Requests[0].Body)["contents"]!;
        Assert.Equal(3, contents.Count);
        Assert.Equal("Earlier question", (string?)contents[0]["parts"]![0]!["text"]);
        Assert.Equal("Earlier answer", (string?)contents[1]["parts"]![0]!["text"]);
        Assert.Equal("New question", (string?)contents[2]["parts"]![0]!["text"]);
    }

    [Fact]
    public async Task The_key_is_in_the_header_and_in_no_request_uri()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));

        await chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);

        Assert.Equal(ApiKey, handler.Requests[0].Headers["x-goog-api-key"]);
        Assert.DoesNotContain(ApiKey, handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task A_429_response_reports_the_quota_message()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.TooManyRequests, """{"error":{"code":429,"message":"Resource exhausted","status":"RESOURCE_EXHAUSTED"}}"""));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);

        Assert.Equal("Gemini's limit for this key was reached; try again in a minute or use a billed key.", error.Message);
        Assert.Equal(429, error.Status);
    }

    [Fact]
    public async Task A_400_response_reports_the_bodys_message()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"API key not valid"}}"""));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);

        Assert.Equal("Gemini refused the key or the model: API key not valid", error.Message);
    }

    [Fact]
    public async Task A_second_call_while_one_runs_is_refused()
    {
        var gate = new TaskCompletionSource<HttpResponseMessage>();
        var (chat, handler) = NewChat();
        handler.Enqueue(() => gate.Task);

        var first = chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);
        await WaitUntil(() => handler.Requests.Count == 1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => chat.SendAsync("Again", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None));
        Assert.Equal("A message is already being answered", error.Message);

        gate.SetResult(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        await first.WaitAsync(Wait);
    }

    [Fact]
    public async Task Cancelling_during_a_tool_invocation_leaves_no_dangling_functionCall_in_history()
    {
        var invokeStarted = new TaskCompletionSource<bool>();
        var (chat, handler) = NewChat((_, _, toolCt) =>
        {
            invokeStarted.TrySetResult(true);
            var tcs = new TaskCompletionSource<JObject>();
            toolCt.Register(() => tcs.TrySetCanceled(toolCt));
            return tcs.Task;
        });
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"functionCall":{"name":"find_objects","id":"call-1","args":{}}}]}}]}"""));
        using var cts = new CancellationTokenSource();

        var send = chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, cts.Token);
        await invokeStarted.Task.WaitAsync(Wait);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send).WaitAsync(Wait);

        // The functionCall round never completed: nothing from it belongs in history, so the next send is just the two user turns.
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        await chat.SendAsync("Hi again", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);

        var contents = (JArray)JObject.Parse(handler.Requests[1].Body)["contents"]!;
        Assert.Equal(2, contents.Count);
        Assert.Equal("Hi", (string?)contents[0]["parts"]![0]!["text"]);
        Assert.Equal("Hi again", (string?)contents[1]["parts"]![0]!["text"]);
        Assert.DoesNotContain(contents, c => ((JArray?)c["parts"])?.Any(p => p["functionCall"] is not null) == true);
    }

    [Fact]
    public async Task A_promptFeedback_only_response_reports_the_block_reason_and_keeps_history_valid()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"promptFeedback":{"blockReason":"SAFETY"}}"""));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);
        Assert.Equal("Gemini did not answer: SAFETY", error.Message);

        // Nothing was added for the blocked round: the next send is just the two user turns.
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        await chat.SendAsync("Hi again", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);

        var contents = (JArray)JObject.Parse(handler.Requests[1].Body)["contents"]!;
        Assert.Equal(2, contents.Count);
        Assert.Equal("Hi", (string?)contents[0]["parts"]![0]!["text"]);
        Assert.Equal("Hi again", (string?)contents[1]["parts"]![0]!["text"]);
    }

    [Fact]
    public async Task A_candidate_with_a_block_finishReason_and_no_parts_reports_it()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{},"finishReason":"SAFETY"}]}"""));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);

        Assert.Equal("Gemini did not answer: SAFETY", error.Message);
    }

    [Fact]
    public async Task A_malformed_sse_payload_reports_an_unreadable_answer()
    {
        var (chat, handler) = NewChat();
        handler.Enqueue(FakeHandler.Sse("{not json"));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);
        Assert.Equal("Gemini sent an unreadable answer", error.Message);

        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}"""));
        await chat.SendAsync("Hi again", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);
        var contents = (JArray)JObject.Parse(handler.Requests[1].Body)["contents"]!;
        Assert.Equal(2, contents.Count);
    }

    [Fact]
    public async Task A_key_echoed_in_an_error_body_is_scrubbed()
    {
        var (chat, handler) = NewChat();
        var errorBody = new JObject { ["error"] = new JObject { ["code"] = 403, ["message"] = "Key " + ApiKey + " is invalid" } }.ToString(Newtonsoft.Json.Formatting.None);
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.Forbidden, errorBody));

        var error = await Assert.ThrowsAsync<GeminiException>(() => chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None)).WaitAsync(Wait);

        Assert.DoesNotContain(ApiKey, error.Message);
        Assert.Contains("***", error.Message);
    }

    [Fact]
    public async Task Cancelling_mid_stream_drops_the_partial_model_turn_and_keeps_the_user_turn()
    {
        var (chat, handler) = NewChat();
        var stream = new BlockingStream();
        handler.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        handler.Enqueue(FakeHandler.Sse("""{"candidates":[{"content":{"parts":[{"text":"second try"}]}}]}"""));
        using var cts = new CancellationTokenSource();

        var send = chat.SendAsync("Hi", Array.Empty<(byte[], string)>(), _ => { }, cts.Token);
        await WaitUntil(() => stream.Blocked);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send).WaitAsync(Wait);

        // The user turn stayed, and the partial model turn was dropped: a later send resends just the one user turn.
        await chat.SendAsync("Hi again", Array.Empty<(byte[], string)>(), _ => { }, CancellationToken.None);
        var contents = (JArray)JObject.Parse(handler.Requests[1].Body)["contents"]!;
        Assert.Equal(2, contents.Count);
        Assert.Equal("Hi", (string?)contents[0]["parts"]![0]!["text"]);
        Assert.Equal("Hi again", (string?)contents[1]["parts"]![0]!["text"]);
    }

    private static (TextChat Chat, FakeHandler Handler) NewChat(Func<string, JObject, CancellationToken, Task<JObject>>? invokeTool = null)
    {
        var handler = new FakeHandler();
        var http = new HttpClient(handler);
        var chat = new TextChat(http, ApiKey, () => "gemini-3.8-flash", () => "You are Didyma.", () => new JArray(), invokeTool ?? ((_, _, _) => Task.FromResult(new JObject())));
        return (chat, handler);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    /// <summary>A response stream that blocks the first read until disposed (simulating a real socket cut off by cancellation).</summary>
    private sealed class BlockingStream : Stream
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private volatile bool _disposed;

        public bool Blocked { get; private set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Blocked = true;
            _gate.Wait();
            if (_disposed) throw new ObjectDisposedException(nameof(BlockingStream));
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            _gate.Set();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
