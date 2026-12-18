using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>Something a Live session's server message carried. <see cref="LiveMessages.Parse"/> can return several from one message.</summary>
public abstract record LiveEvent;

/// <summary>The server accepted the setup message; audio and turns may now be sent.</summary>
public sealed record SetupComplete : LiveEvent;

/// <summary>A chunk of the model's spoken answer, 24 kHz mono 16-bit PCM.</summary>
public sealed record AudioOut(byte[] Pcm24k) : LiveEvent;

/// <summary>A transcript of what the user said.</summary>
public sealed record InputText(string Text) : LiveEvent;

/// <summary>A transcript of what the model said.</summary>
public sealed record OutputText(string Text) : LiveEvent;

/// <summary>One function call the model made, to be answered with <see cref="LiveMessages.ToolResponse"/>.</summary>
/// <param name="Args">Empty when the model sent none.</param>
public sealed record ToolCall(string Id, string Name, JObject Args);

/// <summary>The model wants these tools called.</summary>
public sealed record ToolCalls(IReadOnlyList<ToolCall> Calls) : LiveEvent;

/// <summary>The model withdrew these tool calls; a response already sent for them is ignored.</summary>
public sealed record ToolCallsCancelled(IReadOnlyList<string> Ids) : LiveEvent;

/// <summary>The user interrupted the model's spoken answer: stop playing audio already queued for it.</summary>
public sealed record Interrupted : LiveEvent;

/// <summary>The model's turn ended.</summary>
public sealed record TurnComplete : LiveEvent;

/// <summary>The server will close the connection soon; reconnect with the last resumption handle before then.</summary>
public sealed record GoAway(TimeSpan TimeLeft) : LiveEvent;

/// <summary>A session resumption handle to reconnect with.</summary>
/// <param name="Resumable">False means the session cannot be resumed at all.</param>
public sealed record Resumption(string? Handle, bool Resumable) : LiveEvent;

/// <summary>The message could not be parsed, or the server reported an error.</summary>
public sealed record ServerError(string Message) : LiveEvent;
