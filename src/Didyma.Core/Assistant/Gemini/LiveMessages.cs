using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>A Live session's model, system instruction, tool declarations and voice (null or empty: the model's default voice).</summary>
public sealed record LiveConfig(string Model, string SystemInstruction, JArray Tools, string? Voice);

/// <summary>One turn of context sent before the live conversation starts.</summary>
/// <param name="Role">"user" or "model".</param>
/// <param name="Image">Raw image bytes, sent alongside <paramref name="Text"/> as inline data when not null.</param>
public sealed record ContextTurn(string Role, string Text, byte[]? Image = null, string? ImageMime = null);

/// <summary>Builds and parses BidiGenerateContent WebSocket messages for a Gemini Live session.</summary>
public static class LiveMessages
{
    /// <summary>The setup message that opens the session.</summary>
    public static string Setup(LiveConfig config, string? resumptionHandle)
    {
        var model = config.Model.StartsWith("models/", StringComparison.Ordinal) ? config.Model : "models/" + config.Model;
        var generationConfig = new JObject { ["responseModalities"] = new JArray("AUDIO") };
        if (!string.IsNullOrEmpty(config.Voice))
        {
            generationConfig["speechConfig"] = new JObject
            {
                ["voiceConfig"] = new JObject { ["prebuiltVoiceConfig"] = new JObject { ["voiceName"] = config.Voice } },
            };
        }

        var setup = new JObject
        {
            ["model"] = model,
            ["generationConfig"] = generationConfig,
            ["systemInstruction"] = new JObject { ["parts"] = new JArray(new JObject { ["text"] = config.SystemInstruction }) },
            ["tools"] = config.Tools,
            // Gemini decides when the user has finished: a quiet office, so speech must be clear to start a turn (the
            // assistant's own voice from a speaker should not), and 0.7 s of silence ends it.
            ["realtimeInputConfig"] = new JObject
            {
                ["automaticActivityDetection"] = new JObject
                {
                    ["startOfSpeechSensitivity"] = "START_SENSITIVITY_LOW",
                    ["endOfSpeechSensitivity"] = "END_SENSITIVITY_HIGH",
                    ["prefixPaddingMs"] = 300,
                    ["silenceDurationMs"] = 700,
                },
            },
            ["inputAudioTranscription"] = new JObject(),
            ["outputAudioTranscription"] = new JObject(),
            ["contextWindowCompression"] = new JObject { ["slidingWindow"] = new JObject() },
            ["sessionResumption"] = string.IsNullOrEmpty(resumptionHandle) ? new JObject() : new JObject { ["handle"] = resumptionHandle },
        };
        return new JObject { ["setup"] = setup }.ToString(Formatting.None);
    }

    /// <summary>A chunk of 16 kHz mono PCM audio input.</summary>
    public static string Audio(byte[] pcm16kMono) =>
        new JObject
        {
            ["realtimeInput"] = new JObject
            {
                ["audio"] = new JObject { ["data"] = Convert.ToBase64String(pcm16kMono), ["mimeType"] = "audio/pcm;rate=16000" },
            },
        }.ToString(Formatting.None);

    /// <summary>The microphone closed: Gemini takes what it heard so far as the end of the user's speech.</summary>
    public static string AudioStreamEnd() => new JObject { ["realtimeInput"] = new JObject { ["audioStreamEnd"] = true } }.ToString(Formatting.None);

    /// <summary>Text or image turns sent as client content, such as context replayed before the live conversation starts.</summary>
    public static string Turns(IEnumerable<ContextTurn> turns, bool turnComplete)
    {
        var contents = turns.Select(turn =>
        {
            var parts = new JArray();
            if (!string.IsNullOrEmpty(turn.Text)) parts.Add(new JObject { ["text"] = turn.Text });
            if (turn.Image is not null) parts.Add(new JObject { ["inlineData"] = new JObject { ["mimeType"] = turn.ImageMime, ["data"] = Convert.ToBase64String(turn.Image) } });
            return new JObject { ["role"] = turn.Role, ["parts"] = parts };
        });

        return new JObject { ["clientContent"] = new JObject { ["turns"] = new JArray(contents), ["turnComplete"] = turnComplete } }.ToString(Formatting.None);
    }

    /// <summary>Answers to tool calls the model made.</summary>
    public static string ToolResponse(IEnumerable<(string Id, string Name, JObject Response)> responses) =>
        new JObject
        {
            ["toolResponse"] = new JObject
            {
                ["functionResponses"] = new JArray(responses.Select(r => new JObject { ["id"] = r.Id, ["name"] = r.Name, ["response"] = r.Response })),
            },
        }.ToString(Formatting.None);

    /// <summary>
    /// Parses one server message into the events it carries, in order: SetupComplete, Resumption, GoAway,
    /// ToolCalls, ToolCallsCancelled, InputText, AudioOut (one per inline-data part), OutputText, Interrupted,
    /// TurnComplete. Unknown fields are ignored. Malformed JSON or a top-level error becomes a single ServerError.
    /// Never throws: a part of the message with an unexpected shape (invalid base64 audio, a malformed tool
    /// call or cancellation) becomes a ServerError in its place instead of stopping the rest of the parse.
    /// </summary>
    public static IReadOnlyList<LiveEvent> Parse(string json)
    {
        JObject message;
        try
        {
            message = JObject.Parse(json);
        }
        catch (JsonException)
        {
            return new LiveEvent[] { new ServerError("Malformed message from Gemini") };
        }

        if (message["error"] is JObject error) return new LiveEvent[] { new ServerError(AsString(Field(error, "message")) ?? "Gemini reported an error") };

        var events = new List<LiveEvent>();
        if (message["setupComplete"] is not null) events.Add(new SetupComplete());

        if (message["sessionResumptionUpdate"] is JObject resumption)
        {
            events.Add(new Resumption(AsString(Field(resumption, "newHandle")), AsBool(Field(resumption, "resumable"))));
        }

        if (message["goAway"] is JObject goAway) events.Add(new GoAway(ParseTimeLeft(AsString(Field(goAway, "timeLeft")))));

        if (message["toolCall"] is JObject toolCall)
        {
            if (Field(toolCall, "functionCalls") is JArray functionCalls && functionCalls.All(c => c.Type == JTokenType.Object))
            {
                events.Add(new ToolCalls(functionCalls.Cast<JObject>()
                    .Select(c => new ToolCall(AsString(c["id"]) ?? "", AsString(c["name"]) ?? "", c["args"] as JObject ?? new JObject()))
                    .ToList()));
            }
            else
            {
                events.Add(new ServerError("Invalid tool call"));
            }
        }

        if (message["toolCallCancellation"] is JObject cancellation)
        {
            if (Field(cancellation, "ids") is JArray ids && ids.All(i => i.Type == JTokenType.String))
            {
                events.Add(new ToolCallsCancelled(ids.Select(i => (string)i!).ToList()));
            }
            else
            {
                events.Add(new ServerError("Invalid tool call cancellation"));
            }
        }

        if (message["serverContent"] is JObject serverContent)
        {
            if (AsString(Field(serverContent, "inputTranscription", "text")) is { } inputText) events.Add(new InputText(inputText));

            if (Field(serverContent, "modelTurn", "parts") is JArray parts)
            {
                foreach (var part in parts.OfType<JObject>())
                {
                    var data = AsString(Field(part, "inlineData", "data"));
                    if (data is null) continue;
                    try
                    {
                        events.Add(new AudioOut(Convert.FromBase64String(data)));
                    }
                    catch (FormatException)
                    {
                        events.Add(new ServerError("Invalid audio data"));
                    }
                }
            }

            if (AsString(Field(serverContent, "outputTranscription", "text")) is { } outputText) events.Add(new OutputText(outputText));
            if (AsBool(Field(serverContent, "interrupted"))) events.Add(new Interrupted());
            if (AsBool(Field(serverContent, "turnComplete"))) events.Add(new TurnComplete());
        }

        return events;
    }

    /// <summary>Walks a chain of object fields; null, as soon as a step is missing or not an object (so the final field can still be any type).</summary>
    private static JToken? Field(JToken? token, params string[] path)
    {
        foreach (var name in path)
        {
            token = (token as JObject)?[name];
            if (token is null) return null;
        }

        return token;
    }

    /// <summary>The token's string value, or null if it is missing, an object or an array (which cannot be cast to string).</summary>
    private static string? AsString(JToken? token) => token is JObject or JArray ? null : (string?)token;

    /// <summary>Whether the token is literally the JSON value true; never throws for a differently shaped token.</summary>
    private static bool AsBool(JToken? token) => token is JValue { Type: JTokenType.Boolean } value && (bool)value.Value!;

    private static TimeSpan ParseTimeLeft(string? timeLeft)
    {
        if (timeLeft is null || !timeLeft.EndsWith("s", StringComparison.Ordinal)) return TimeSpan.Zero;
        return double.TryParse(timeLeft.Substring(0, timeLeft.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;
    }
}
