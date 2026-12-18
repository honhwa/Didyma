using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Didyma.Core.Tests.Assistant;

/// <summary>An in-memory WebSocket: the test queues the server's frames and reads the frames the client sent.</summary>
internal sealed class FakeWebSocket : WebSocket
{
    private readonly Channel<(byte[] Data, WebSocketMessageType Type, bool EndOfMessage)> _incoming =
        Channel.CreateUnbounded<(byte[] Data, WebSocketMessageType Type, bool EndOfMessage)>();
    private readonly ConcurrentQueue<string> _sent = new();
    private volatile WebSocketState _state = WebSocketState.Open;
    private int _reads;

    /// <summary>Whether a setup message is answered with setupComplete, as the server does.</summary>
    public bool AnswerSetup { get; init; } = true;

    /// <summary>Every text frame the client sent or tried to send, in order (a send on a closed socket is recorded, then fails).</summary>
    public IReadOnlyList<string> Sent => _sent.ToArray();

    /// <summary>Whether the client started sending a close frame.</summary>
    public bool ClosedByClient { get; private set; }

    /// <summary>When true, sends fail as on a connection that just died.</summary>
    public bool FailSends { get; set; }

    /// <summary>When set, a client close waits for it, so the server can still send frames to the closing client.</summary>
    public Task? CloseGate { get; init; }

    /// <summary>How many times the client called ReceiveAsync: one more than the frames it has finished handling.</summary>
    public int Reads => _reads;

    public override WebSocketCloseStatus? CloseStatus => _state is WebSocketState.Open ? null : WebSocketCloseStatus.NormalClosure;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => _state;

    public override string? SubProtocol => null;

    /// <summary>Queues a text frame from the server; <paramref name="endOfMessage"/> false leaves the message to be continued by the next frame.</summary>
    public void Receive(string json, bool endOfMessage = true) =>
        _incoming.Writer.TryWrite((Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage));

    /// <summary>Queues a binary frame from the server holding UTF-8 JSON, as Gemini Live sends them.</summary>
    public void ReceiveBinary(string json) =>
        _incoming.Writer.TryWrite((Encoding.UTF8.GetBytes(json), WebSocketMessageType.Binary, true));

    /// <summary>The server closes the connection after the frames already queued.</summary>
    public void CloseFromServer() => _incoming.Writer.TryComplete();

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _reads);
        if (await _incoming.Reader.WaitToReadAsync(cancellationToken) && _incoming.Reader.TryRead(out var frame))
        {
            // Test frames are far smaller than the session's receive buffer.
            frame.Data.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(frame.Data.Length, frame.Type, frame.EndOfMessage);
        }

        if (_state == WebSocketState.Aborted) throw new WebSocketException(WebSocketError.InvalidState);
        _state = ClosedByClient ? WebSocketState.Closed : WebSocketState.CloseReceived;
        return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, null);
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        var text = Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count);
        _sent.Enqueue(text);
        if (FailSends) throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        if (_state is not (WebSocketState.Open or WebSocketState.CloseReceived)) throw new WebSocketException(WebSocketError.InvalidState);
        if (AnswerSetup && text.StartsWith("{\"setup\"", StringComparison.Ordinal)) Receive("{\"setupComplete\":{}}");
        return Task.CompletedTask;
    }

    public override async Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        if (_state == WebSocketState.Aborted) throw new WebSocketException(WebSocketError.InvalidState);
        ClosedByClient = true;
        if (CloseGate is not null) await CloseGate;
        _state = _state == WebSocketState.CloseReceived ? WebSocketState.Closed : WebSocketState.CloseSent;
        _incoming.Writer.TryComplete(); // the server answers with its own close
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort()
    {
        if (_state != WebSocketState.Closed) _state = WebSocketState.Aborted;
        _incoming.Writer.TryComplete();
    }

    public override void Dispose() => Abort();
}
