using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Assistant.Gemini;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class LiveSessionTests
{
    private const string ToolCallFrame = """{"toolCall":{"functionCalls":[{"id":"call-1","name":"find_objects","args":{"name":"FlightLeg"}}]}}""";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly LiveConfig Config = new("gemini-3.8-live", "You are Didyma.", new JArray(), null);

    [Fact]
    public async Task Start_sends_the_setup_first_and_completes_on_setupComplete()
    {
        var server = new Server();
        using var session = server.Session();

        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.Equal("models/gemini-3.8-live", (string?)JObject.Parse(server.Socket(0).Sent[0])["setup"]?["model"]);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task Start_with_a_resumption_handle_resumes_that_session()
    {
        var server = new Server();
        using var session = server.Session();

        await session.StartAsync("handle-0", CancellationToken.None).WaitAsync(Wait);

        Assert.Equal("handle-0", (string?)JObject.Parse(server.Socket(0).Sent[0])["setup"]?["sessionResumption"]?["handle"]);
    }

    [Fact]
    public async Task Start_times_out_without_setupComplete()
    {
        var server = new Server(_ => new FakeWebSocket { AnswerSetup = false });
        using var session = server.Session();
        session.SetupTimeout = TimeSpan.FromMilliseconds(50);

        await Assert.ThrowsAsync<TimeoutException>(() => session.StartAsync(CancellationToken.None)).WaitAsync(Wait);

        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task Talking_sends_activity_start_audio_and_activity_end()
    {
        var server = new Server();
        using var session = server.Session();
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        await session.BeginTalkAsync();
        await session.SendAudioAsync(new byte[] { 1, 2 });
        await session.EndTalkAsync();

        var sent = server.Socket(0).Sent.Skip(1).Select(JObject.Parse).ToArray();
        Assert.NotNull(sent[0]["realtimeInput"]?["activityStart"]);
        Assert.Equal("AQI=", (string?)sent[1]["realtimeInput"]?["audio"]?["data"]);
        Assert.NotNull(sent[2]["realtimeInput"]?["activityEnd"]);
    }

    [Fact]
    public async Task A_binary_frame_is_parsed_like_a_text_frame()
    {
        var server = new Server(_ =>
        {
            var socket = new FakeWebSocket { AnswerSetup = false };
            socket.ReceiveBinary("""{"setupComplete":{}}""");
            return socket;
        });
        using var session = server.Session();

        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task A_message_split_across_two_frames_is_reassembled()
    {
        var server = new Server(_ =>
        {
            var socket = new FakeWebSocket { AnswerSetup = false };
            socket.Receive("""{"setupCom""", endOfMessage: false);
            socket.Receive("""plete":{}}""");
            return socket;
        });
        using var session = server.Session();

        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task A_tool_call_is_answered_with_its_id_and_name()
    {
        var server = new Server();
        ToolCall? invoked = null;
        using var session = server.Session((call, _) =>
        {
            invoked = call;
            return Task.FromResult(new JObject { ["count"] = 3 });
        });
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).Receive(ToolCallFrame);
        await Until(() => Responses(server.Socket(0)).Length == 1);

        var response = Responses(server.Socket(0))[0];
        Assert.Equal("call-1", (string?)response["id"]);
        Assert.Equal("find_objects", (string?)response["name"]);
        Assert.Equal(3, (int?)response["response"]?["count"]);
        Assert.Equal("FlightLeg", (string?)invoked!.Args["name"]);
    }

    [Fact]
    public async Task Two_tool_calls_run_concurrently_and_are_both_answered()
    {
        var server = new Server();
        var started = 0;
        var bothStarted = new TaskCompletionSource();
        using var session = server.Session(async (call, _) =>
        {
            if (Interlocked.Increment(ref started) == 2) bothStarted.SetResult();
            await bothStarted.Task.WaitAsync(Wait); // run one at a time, the first call would time out here
            return new JObject { ["name"] = call.Name };
        });
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).Receive("""{"toolCall":{"functionCalls":[{"id":"call-1","name":"find_objects","args":{}},{"id":"call-2","name":"describe_table","args":{}}]}}""");
        await Until(() => Responses(server.Socket(0)).Length == 2);

        var responses = Responses(server.Socket(0)).OrderBy(r => (string?)r["id"]).ToArray();
        Assert.Equal("find_objects", (string?)responses[0]["response"]?["name"]);
        Assert.Equal("describe_table", (string?)responses[1]["response"]?["name"]);
    }

    [Fact]
    public async Task A_tool_that_throws_is_answered_with_its_error()
    {
        var server = new Server();
        using var session = server.Session((_, _) => throw new InvalidOperationException("No query window is open"));
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).Receive(ToolCallFrame);
        await Until(() => Responses(server.Socket(0)).Length == 1);

        Assert.Equal("No query window is open", (string?)Responses(server.Socket(0))[0]["response"]?["error"]);
    }

    [Fact]
    public async Task A_cancelled_tool_call_is_not_answered()
    {
        var server = new Server();
        var token = new TaskCompletionSource<CancellationToken>();
        var finish = new TaskCompletionSource<JObject>();
        using var session = server.Session((_, ct) =>
        {
            token.SetResult(ct);
            return finish.Task; // ignores its token, so only the session can hold the answer back
        });
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        server.Socket(0).Receive(ToolCallFrame);
        var ct = await token.Task.WaitAsync(Wait);

        server.Socket(0).Receive("""{"toolCallCancellation":{"ids":["call-1"]}}""");
        await Until(() => ct.IsCancellationRequested);
        finish.SetResult(new JObject { ["count"] = 3 });
        await Task.Delay(100);

        Assert.Empty(Responses(server.Socket(0)));
    }

    [Fact]
    public async Task A_tool_call_from_the_replaced_socket_is_not_answered_on_the_new_one()
    {
        var server = new Server();
        var token = new TaskCompletionSource<CancellationToken>();
        var finish = new TaskCompletionSource<JObject>();
        using var session = server.Session((_, ct) =>
        {
            token.SetResult(ct);
            return finish.Task;
        });
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        var first = server.Socket(0);
        first.Receive(ToolCallFrame);
        await token.Task.WaitAsync(Wait);

        first.Receive("""{"goAway":{"timeLeft":"10s"}}""");
        await Until(() => server.Count == 2 && first.ClosedByClient);
        finish.SetResult(new JObject { ["count"] = 3 });
        await Task.Delay(100);

        Assert.Empty(Responses(server.Socket(1)));
        Assert.Empty(Responses(first));
    }

    [Fact]
    public async Task A_send_on_a_connection_that_just_died_says_disconnected()
    {
        var server = new Server();
        using var session = server.Session();
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).FailSends = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAudioAsync(new byte[] { 1 })).WaitAsync(Wait);

        Assert.Equal("Disconnected", error.Message);
    }

    [Fact]
    public async Task Talking_through_a_reconnect_restarts_the_activity_on_the_new_socket()
    {
        var server = new Server();
        using var session = server.Session();
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        await session.BeginTalkAsync();
        server.Socket(0).CloseFromServer();
        await Until(() => server.Socket(0).ClosedByClient);
        await session.SendAudioAsync(new byte[] { 1, 2 });

        var sent = server.Socket(1).Sent.Select(JObject.Parse).ToArray();
        Assert.NotNull(sent[0]["setup"]);
        Assert.NotNull(sent[1]["realtimeInput"]?["activityStart"]);
        Assert.NotNull(sent[2]["realtimeInput"]?["audio"]);

        await session.EndTalkAsync();
        server.Socket(1).CloseFromServer();
        await Until(() => server.Socket(1).ClosedByClient);

        Assert.Single(server.Socket(2).Sent); // only the setup: the user is no longer talking
    }

    [Fact]
    public async Task Dispose_during_start_does_not_throw_and_leaves_the_session_closed()
    {
        var server = new Server(_ => new FakeWebSocket { AnswerSetup = false });
        var session = server.Session();
        var start = session.StartAsync(CancellationToken.None);
        await Until(() => server.Count == 1 && server.Socket(0).Sent.Count == 1);

        session.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(Wait);
        await Until(() => server.Socket(0).State == WebSocketState.Aborted);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task Dispose_during_a_reconnect_does_not_throw_and_leaves_the_session_closed()
    {
        var server = new Server(n => new FakeWebSocket { AnswerSetup = n == 0 });
        var session = server.Session();
        var errors = new ConcurrentQueue<string>();
        session.Received += e =>
        {
            if (e is ServerError error) errors.Enqueue(error.Message);
        };
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        server.Socket(0).Receive("""{"goAway":{"timeLeft":"10s"}}""");
        await Until(() => server.Count == 2 && server.Socket(1).Sent.Count == 1);

        session.Dispose();

        await Until(() => server.Socket(1).State == WebSocketState.Aborted && server.Socket(0).ClosedByClient);
        Assert.False(session.IsOpen);
        Assert.Empty(errors); // disposed, not disconnected
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginTalkAsync()).WaitAsync(Wait);
    }

    [Fact]
    public async Task A_throwing_event_handler_does_not_stop_the_session()
    {
        var server = new Server();
        using var session = server.Session();
        session.Received += _ => throw new InvalidOperationException("handler failed");
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).Receive("""{"serverContent":{"outputTranscription":{"text":"Hello"}}}""");
        server.Socket(0).Receive(ToolCallFrame);

        await Until(() => Responses(server.Socket(0)).Length == 1);
    }

    [Fact]
    public async Task After_goAway_the_session_reconnects_with_the_last_resumable_handle()
    {
        var server = new Server();
        using var session = server.Session();
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        var first = server.Socket(0);

        first.Receive("""{"sessionResumptionUpdate":{"newHandle":"handle-1","resumable":true}}""");
        first.Receive("""{"sessionResumptionUpdate":{"resumable":false}}""");
        first.Receive("""{"goAway":{"timeLeft":"10s"}}""");
        await Until(() => server.Count == 2 && first.ClosedByClient);

        Assert.Equal("handle-1", (string?)JObject.Parse(server.Socket(1).Sent[0])["setup"]?["sessionResumption"]?["handle"]);
        await session.BeginTalkAsync();
        Assert.NotNull(JObject.Parse(server.Socket(1).Sent.Last())["realtimeInput"]?["activityStart"]);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task A_late_handle_from_the_replaced_socket_is_ignored()
    {
        var closeGate = new TaskCompletionSource();
        var server = new Server(n => new FakeWebSocket { CloseGate = n == 0 ? closeGate.Task : null });
        using var session = server.Session();
        var handles = new ConcurrentQueue<string?>();
        session.Received += e =>
        {
            if (e is Resumption resumption) handles.Enqueue(resumption.Handle);
        };
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        var first = server.Socket(0);

        first.Receive("""{"sessionResumptionUpdate":{"newHandle":"handle-1","resumable":true}}""");
        first.Receive("""{"goAway":{"timeLeft":"10s"}}""");
        await Until(() => first.ClosedByClient); // swapped; the gate keeps the first socket readable
        server.Socket(1).Receive("""{"sessionResumptionUpdate":{"newHandle":"handle-2","resumable":true}}""");
        await Until(() => handles.Contains("handle-2"));
        first.Receive("""{"sessionResumptionUpdate":{"newHandle":"stale-handle","resumable":true}}""");
        await Until(() => first.Reads >= 5); // setupComplete, handle-1, goAway and the stale update all handled
        closeGate.SetResult();

        server.Socket(1).Receive("""{"goAway":{"timeLeft":"10s"}}""");
        await Until(() => server.Count == 3 && server.Socket(2).Sent.Count > 0);

        Assert.Equal("handle-2", (string?)JObject.Parse(server.Socket(2).Sent[0])["setup"]?["sessionResumption"]?["handle"]);
        Assert.DoesNotContain("stale-handle", handles);
    }

    [Fact]
    public async Task A_server_that_keeps_dropping_the_session_ends_it_after_three_reconnects()
    {
        var server = new Server(_ =>
        {
            var socket = new FakeWebSocket { AnswerSetup = false };
            socket.Receive("""{"setupComplete":{}}""");
            socket.CloseFromServer();
            return socket;
        });
        using var session = server.Session();
        var errors = new ConcurrentQueue<string>();
        session.Received += e =>
        {
            if (e is ServerError error) errors.Enqueue(error.Message);
        };

        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        await Until(() => errors.Contains("Disconnected"));

        Assert.Equal(4, server.Count);
        Assert.False(session.IsOpen);
    }

    [Fact]
    public async Task Reconnects_older_than_a_minute_no_longer_count_against_the_cap()
    {
        var server = new Server();
        using var session = server.Session();
        var now = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        session.Now = () => now;
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        for (var i = 0; i < 3; i++)
        {
            var socket = server.Socket(i);
            socket.CloseFromServer();
            await Until(() => socket.ClosedByClient);
        }

        now = now.AddSeconds(61);
        server.Socket(3).CloseFromServer();
        await Until(() => server.Socket(3).ClosedByClient);

        Assert.Equal(5, server.Count);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task After_an_unexpected_close_audio_waits_for_the_reconnect()
    {
        var server = new Server(n => new FakeWebSocket { AnswerSetup = n == 0 });
        using var session = server.Session();
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).CloseFromServer();
        await Until(() => server.Count == 2 && server.Socket(1).Sent.Count == 1);
        var audio = session.SendAudioAsync(new byte[] { 1, 2 });
        await Task.Delay(50);
        Assert.False(audio.IsCompleted);

        server.Socket(1).Receive("""{"setupComplete":{}}""");
        await audio.WaitAsync(Wait);

        Assert.NotNull(JObject.Parse(server.Socket(1).Sent[1])["realtimeInput"]?["audio"]);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public async Task A_failed_reconnect_reports_disconnected_and_closes_the_session()
    {
        var server = new Server(n => n == 0 ? new FakeWebSocket() : throw new WebSocketException("refused"));
        using var session = server.Session();
        var errors = new ConcurrentQueue<string>();
        session.Received += e =>
        {
            if (e is ServerError error) errors.Enqueue(error.Message);
        };
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);

        server.Socket(0).Receive("""{"goAway":{"timeLeft":"1s"}}""");
        await Until(() => errors.Contains("Disconnected"));

        Assert.False(session.IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginTalkAsync()).WaitAsync(Wait);
    }

    [Fact]
    public async Task Dispose_during_a_tool_call_does_not_throw_and_sends_nothing_after()
    {
        var server = new Server();
        var token = new TaskCompletionSource<CancellationToken>();
        var finish = new TaskCompletionSource<JObject>();
        var session = server.Session((_, ct) =>
        {
            token.SetResult(ct);
            return finish.Task;
        });
        await session.StartAsync(CancellationToken.None).WaitAsync(Wait);
        var socket = server.Socket(0);
        socket.Receive(ToolCallFrame);
        var ct = await token.Task.WaitAsync(Wait);

        session.Dispose();
        session.Dispose();
        await Until(() => ct.IsCancellationRequested && socket.ClosedByClient);
        var sentAtDispose = socket.Sent.Count;
        finish.SetResult(new JObject { ["count"] = 3 });
        await Task.Delay(100);

        Assert.Equal(sentAtDispose, socket.Sent.Count);
        Assert.False(session.IsOpen);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAudioAsync(new byte[] { 1 })).WaitAsync(Wait);
    }

    [Fact]
    public async Task A_failed_connect_never_shows_the_key()
    {
        const string key = "AIzaSyTest+Key/0123456789=";
        Uri? used = null;
        string? header = null;
        using var session = new LiveSession(
            (uri, apiKey, _) =>
            {
                (used, header) = (uri, apiKey);
                throw new WebSocketException(
                    "Unable to connect to " + uri + " | " + uri.AbsoluteUri + " with key " + Uri.EscapeDataString(apiKey),
                    new InvalidOperationException("Proxy refused " + uri.OriginalString + " with key " + key));
            },
            key,
            Config,
            (_, _) => Task.FromResult(new JObject()));

        var error = await Assert.ThrowsAsync<WebSocketException>(() => session.StartAsync(CancellationToken.None)).WaitAsync(Wait);

        // The key goes in the x-goog-api-key header the connect sets, never in the URI.
        Assert.Equal(LiveSession.Endpoint, used);
        Assert.Empty(used!.Query);
        Assert.Equal(key, header);
        Assert.StartsWith("Could not reach Gemini (proxy or network): Unable to connect to ", error.Message);
        Assert.Contains("Proxy refused", error.Message);
        Assert.DoesNotContain(key, error.ToString());
        Assert.DoesNotContain(Uri.EscapeDataString(key), error.ToString());
    }

    private static JObject[] Responses(FakeWebSocket socket) =>
        socket.Sent.Select(JObject.Parse)
            .SelectMany(m => m["toolResponse"]?["functionResponses"]?.Children<JObject>() ?? Enumerable.Empty<JObject>())
            .ToArray();

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    /// <summary>Hands out a new socket per connect (made by <paramref name="create"/> from the connect's index), so a reconnect gets its own.</summary>
    private sealed class Server(Func<int, FakeWebSocket>? create = null)
    {
        private readonly List<FakeWebSocket> _sockets = new();

        public int Count
        {
            get
            {
                lock (_sockets) return _sockets.Count;
            }
        }

        public FakeWebSocket Socket(int index)
        {
            lock (_sockets) return _sockets[index];
        }

        public LiveSession Session(Func<ToolCall, CancellationToken, Task<JObject>>? invokeTool = null) =>
            new(Connect, "test-key", Config, invokeTool ?? ((_, _) => Task.FromResult(new JObject())));

        private Task<WebSocket> Connect(Uri uri, string apiKey, CancellationToken ct)
        {
            lock (_sockets)
            {
                var socket = create?.Invoke(_sockets.Count) ?? new FakeWebSocket();
                _sockets.Add(socket);
                return Task.FromResult<WebSocket>(socket);
            }
        }
    }
}
