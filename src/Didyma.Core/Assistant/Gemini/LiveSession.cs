using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>
/// One Gemini Live (BidiGenerateContent) WebSocket session: setup, push-to-talk audio, context turns, tool calls
/// answered as each completes, and a reconnect with the last resumption handle when the connection goes away.
/// Server messages are read on a background task; sends are serialized.
/// </summary>
public sealed class LiveSession : IDisposable
{
    private const int MaxReconnects = 3;
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(1);

    private readonly Func<Uri, string, CancellationToken, Task<WebSocket>> _connect;
    private readonly string _apiKey;
    private readonly LiveConfig _config;
    private readonly Func<ToolCall, CancellationToken, Task<JObject>> _invokeTool;

    // Held by every send, and by a connect or reconnect until its setup is confirmed, so sends wait for a reconnect.
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    // Cancelled when the session ends: stops connects, sends and running tool calls (never disposed, so it is always safe to use).
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _toolCalls = new();
    private readonly Queue<DateTime> _reconnects = new(); // times of recent reconnects; used under the send lock
    private volatile WebSocket? _socket;
    private volatile string? _handle;
    private int _generations; // connections made so far; incremented under the send lock
    private volatile int _current; // the connection whose events are handled: the last one to complete its setup
    private volatile bool _open;
    private bool _talking; // between BeginTalkAsync and EndTalkAsync; used under the send lock
    private int _started;
    private int _disposed;

    /// <summary>Creates a session; nothing connects before <see cref="StartAsync"/>.</summary>
    /// <param name="connect">
    /// Creates a socket and connects it to the given URI with the given API key in its <c>x-goog-api-key</c> request
    /// header (proxy and credentials are its concern too). Never log the key.
    /// </param>
    /// <param name="apiKey">The Gemini API key.</param>
    /// <param name="config">The model, system instruction, tools and voice.</param>
    /// <param name="invokeTool">Runs one tool call; its result is sent back to the model. Cancelled when the model withdraws the call or the session ends.</param>
    public LiveSession(Func<Uri, string, CancellationToken, Task<WebSocket>> connect, string apiKey, LiveConfig config, Func<ToolCall, CancellationToken, Task<JObject>> invokeTool)
    {
        if (string.IsNullOrEmpty(apiKey)) throw new ArgumentException("An API key is required.", nameof(apiKey));
        _connect = connect;
        _apiKey = apiKey;
        _config = config;
        _invokeTool = invokeTool;
    }

    /// <summary>The Live API's WebSocket endpoint.</summary>
    public static Uri Endpoint { get; } = new("wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent");

    /// <summary>Every event parsed from the server's messages, tool calls included, raised on a background thread. A handler's exception is ignored.</summary>
    public event Action<LiveEvent>? Received;

    /// <summary>Whether the session is set up and usable; stays true while it reconnects.</summary>
    public bool IsOpen => _open && Volatile.Read(ref _disposed) == 0;

    /// <summary>How long a connect plus its setup may take.</summary>
    internal TimeSpan SetupTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The clock the reconnect cap counts with.</summary>
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    /// <summary>Connects, sends the setup and waits until the server confirms it.</summary>
    /// <exception cref="TimeoutException">The setup was not confirmed within 15 seconds.</exception>
    /// <exception cref="WebSocketException">The connect failed, or Gemini closed the connection during setup. The message never holds the API key.</exception>
    public Task StartAsync(CancellationToken ct) => StartAsync(null, ct);

    /// <summary>Like <see cref="StartAsync(CancellationToken)"/>, resuming the earlier session that issued <paramref name="resumptionHandle"/> (null: a new one).</summary>
    public async Task StartAsync(string? resumptionHandle, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("The live session was already started.");
        _handle = resumptionHandle; // also what a reconnect resumes until the server hands out a newer one
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ConnectAsync(resumptionHandle, ct).ConfigureAwait(false);
            _open = true;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Marks the start of the user's speech (push-to-talk pressed); a reconnect before <see cref="EndTalkAsync"/> marks it again on the new connection.</summary>
    public Task BeginTalkAsync() => SendAsync(LiveMessages.ActivityStart(), talking: true);

    /// <summary>Sends a chunk of 16 kHz mono 16-bit PCM audio.</summary>
    public Task SendAudioAsync(byte[] pcm) => SendAsync(LiveMessages.Audio(pcm));

    /// <summary>Marks the end of the user's speech (push-to-talk released).</summary>
    public Task EndTalkAsync() => SendAsync(LiveMessages.ActivityEnd(), talking: false);

    /// <summary>Sends text or image turns, such as context replayed before the conversation starts.</summary>
    public Task SendTurnsAsync(IReadOnlyList<ContextTurn> turns, bool turnComplete) => SendAsync(LiveMessages.Turns(turns, turnComplete));

    /// <summary>Closes the socket (best effort, in the background), stops receiving and cancels running tool calls. Never throws.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = Task.Run(ShutDownAsync);
    }

    private async Task ShutDownAsync()
    {
        TryCancel(_stop);

        // Every holder of the lock finishes promptly once _stop is cancelled.
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_socket is { } socket) await CloseAsync(socket).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Sends one message; waits for a reconnect in progress (bounded by its setup timeout).</summary>
    /// <param name="talking">Whether the user is talking once this message is sent, so a reconnect can mark the activity again.</param>
    /// <param name="expected">When given, nothing is sent unless this is still the session's connection.</param>
    /// <param name="drop">Once cancelled, nothing is sent.</param>
    /// <exception cref="InvalidOperationException">The session is not open, or its connection just failed (message "Disconnected").</exception>
    private async Task SendAsync(string json, bool? talking = null, WebSocket? expected = null, CancellationToken drop = default)
    {
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if ((expected is not null && _socket != expected) || drop.IsCancellationRequested) return;
            if (!IsOpen) throw new InvalidOperationException("The live session is not open.");
            if (talking is { } value) _talking = value;
            await _socket!.SendAsync(Utf8(json), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The receive loop sees the same failure and reconnects; the socket's own error says nothing more useful.
            throw new InvalidOperationException("Disconnected");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Connects a new socket, starts reading it, sends the setup and waits for SetupComplete. The caller holds the send lock.</summary>
    private async Task ConnectAsync(string? handle, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        limit.CancelAfter(SetupTimeout);
        WebSocket? socket = null;
        var setup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            socket = await OpenSocketAsync(limit.Token).ConfigureAwait(false);
            var connected = socket;
            var generation = ++_generations;
            _ = Task.Run(() => ReceiveLoopAsync(connected, generation, setup));
            await connected.SendAsync(Utf8(LiveMessages.Setup(_config, handle)), WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
            using (limit.Token.Register(() => setup.TrySetCanceled()))
            {
                await setup.Task.ConfigureAwait(false);
            }

            _socket = connected;
        }
        catch (Exception)
        {
            // Nobody awaits the setup any more: settle it, or observe the receive loop's fault on it, so nothing goes unobserved.
            if (!setup.TrySetCanceled()) _ = setup.Task.Exception;
            socket?.Dispose();
            if (limit.IsCancellationRequested && !ct.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                throw new TimeoutException("Gemini Live did not confirm the session setup in time.");
            }

            throw;
        }
    }

    private async Task<WebSocket> OpenSocketAsync(CancellationToken ct)
    {
        try
        {
            // Off the caller's thread: on .NET Framework, ClientWebSocket.ConnectAsync detects the proxy and resolves DNS synchronously.
            return await Task.Run(() => _connect(Endpoint, _apiKey, ct)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();

            // The connect had the key, so the original exception (its message may quote it) is not passed on.
            var reason = ex.GetBaseException() == ex ? ex.Message : ex.Message + " (" + ex.GetBaseException().Message + ")";
            throw new WebSocketException("Could not reach Gemini (proxy or network): " + Scrub(reason));
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, int generation, TaskCompletionSource<bool> setup)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        string? closeReason = null;
        try
        {
            while (true)
            {
                // Not cancellable: cancelling a receive aborts a ClientWebSocket, which would prevent a clean close.
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    closeReason = result.CloseStatusDescription;
                    break;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                foreach (var e in LiveMessages.Parse(json)) Handle(socket, generation, setup, e);
            }
        }
        catch (Exception)
        {
            // The socket failed, was aborted or was disposed: handled like a close.
        }

        setup.TrySetException(new WebSocketException(string.IsNullOrEmpty(closeReason)
            ? "Gemini Live closed the connection."
            : "Gemini Live closed the connection: " + Scrub(closeReason!)));
        await ReconnectAsync(socket).ConfigureAwait(false);
    }

    private void Handle(WebSocket socket, int generation, TaskCompletionSource<bool> setup, LiveEvent e)
    {
        if (_stop.IsCancellationRequested) return;
        if (e is SetupComplete && !setup.Task.IsCompleted)
        {
            _current = generation; // the swap: from here on, whatever the replaced socket still delivers is dropped
            setup.TrySetResult(true);
        }

        if (generation != _current) return;
        switch (e)
        {
            case Resumption { Resumable: true, Handle: { Length: > 0 } handle }:
                _handle = handle;
                break;
            case GoAway:
                _ = Task.Run(() => ReconnectAsync(socket));
                break;
            case ToolCalls calls:
                foreach (var call in calls.Calls)
                {
                    // Registered here, before the next message is read, so a cancellation right behind the call finds it.
                    var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    _toolCalls[call.Id] = cancel;
                    _ = Task.Run(() => AnswerAsync(call, cancel, socket));
                }

                break;
            case ToolCallsCancelled cancelled:
                foreach (var id in cancelled.Ids)
                {
                    if (_toolCalls.TryGetValue(id, out var cancel)) TryCancel(cancel);
                }

                break;
        }

        Raise(e);
    }

    /// <summary>Runs one tool call and answers it on <paramref name="socket"/>, the connection that made the call (a resumed session never issued its id).</summary>
    private async Task AnswerAsync(ToolCall call, CancellationTokenSource cancel, WebSocket socket)
    {
        try
        {
            JObject response;
            try
            {
                response = await _invokeTool(call, cancel.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancel.IsCancellationRequested)
            {
                response = new JObject { ["error"] = ex.Message };
            }

            // Dropped under the send lock if the model withdrew the call, the session ended or the connection was replaced meanwhile.
            await SendAsync(LiveMessages.ToolResponse(new[] { (call.Id, call.Name, response) }), expected: socket, drop: cancel.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled, or the session closed: there is nobody left to answer.
        }
        finally
        {
            _toolCalls.TryRemove(call.Id, out _);
            cancel.Dispose();
        }
    }

    /// <summary>
    /// Replaces <paramref name="from"/> with a connection resumed from the last handle. If that fails, or the cap of
    /// reconnects within a minute is reached, the session ends. Never throws.
    /// </summary>
    private async Task ReconnectAsync(WebSocket from)
    {
        var failed = false;
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Already replaced (a goAway, then the close that follows it), not yet set up, or the session is over.
            if (!IsOpen || _socket != from) return;
            failed = !CountReconnect();
            if (!failed)
            {
                await ConnectAsync(_handle, CancellationToken.None).ConfigureAwait(false);

                // Still under the lock, so the new connection hears the activity start before any further audio.
                if (_talking) await _socket!.SendAsync(Utf8(LiveMessages.ActivityStart()), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            failed = true;
        }
        finally
        {
            if (failed) _open = false;
            _sendLock.Release();
        }

        if (failed)
        {
            Raise(new ServerError("Disconnected"));
            TryCancel(_stop);
        }

        await CloseAsync(from).ConfigureAwait(false);
    }

    /// <summary>Records a reconnect, unless <see cref="MaxReconnects"/> already happened within <see cref="ReconnectWindow"/> (a server that keeps dropping the session). The caller holds the send lock.</summary>
    private bool CountReconnect()
    {
        var now = Now();
        while (_reconnects.Count > 0 && now - _reconnects.Peek() >= ReconnectWindow) _reconnects.Dequeue();
        if (_reconnects.Count >= MaxReconnects) return false;
        _reconnects.Enqueue(now);
        return true;
    }

    private void Raise(LiveEvent e)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            Received?.Invoke(e);
        }
        catch (Exception)
        {
            // A handler's failure must not stop the receive loop.
        }
    }

    /// <summary>Sends a close frame (best effort, short timeout), then disposes the socket. Never throws.</summary>
    private static async Task CloseAsync(WebSocket socket)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CloseTimeout);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Already closed or aborted.
        }

        socket.Dispose();
    }

    /// <summary>Cancels without letting a registered callback's exception, or a source already disposed, escape.</summary>
    private static void TryCancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (Exception)
        {
            // Nothing to undo.
        }
    }

    /// <summary>Removes the API key, raw or URL-escaped, from text bound for an exception message.</summary>
    private string Scrub(string text) => text.Replace(_apiKey, "***").Replace(Uri.EscapeDataString(_apiKey), "***");

    private static ArraySegment<byte> Utf8(string json) => new(Encoding.UTF8.GetBytes(json));
}
