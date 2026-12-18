using System;
using System.IO;
using System.Linq;
using Didyma.Core.Assistant.Gemini;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class LiveMessagesTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assistant", "Samples", name));

    private static JArray SampleTools() => new()
    {
        new JObject
        {
            ["functionDeclarations"] = new JArray(new JObject { ["name"] = "find_objects", ["description"] = "Resolve a name to database objects." }),
        },
    };

    [Fact]
    public void Setup_with_a_voice_matches_the_sample()
    {
        var config = new LiveConfig("gemini-3.8-live", "You are Didyma, an assistant for SQL Server Management Studio.", SampleTools(), "Kore");

        var json = LiveMessages.Setup(config, null);

        Assert.True(JToken.DeepEquals(JObject.Parse(json), JObject.Parse(Sample("setup-with-voice.json"))));
    }

    [Fact]
    public void Setup_without_a_voice_has_no_speechConfig()
    {
        var config = new LiveConfig("gemini-3.8-live", "System instruction.", new JArray(), null);

        var json = LiveMessages.Setup(config, null);

        var setup = (JObject)JObject.Parse(json)["setup"]!;
        Assert.Null(setup["generationConfig"]!["speechConfig"]);
        Assert.Equal("models/gemini-3.8-live", (string?)setup["model"]);
    }

    [Fact]
    public void Setup_with_a_resumption_handle_sends_it()
    {
        var config = new LiveConfig("gemini-3.8-live", "System instruction.", new JArray(), null);

        var json = LiveMessages.Setup(config, "resume-token");

        var setup = (JObject)JObject.Parse(json)["setup"]!;
        Assert.Equal("resume-token", (string?)setup["sessionResumption"]!["handle"]);
    }

    [Fact]
    public void Audio_base64_round_trips_with_the_16k_mime_type()
    {
        var pcm = new byte[] { 1, 2, 3, 4, 5 };

        var json = LiveMessages.Audio(pcm);

        var audio = (JObject)JObject.Parse(json)["realtimeInput"]!["audio"]!;
        Assert.Equal("audio/pcm;rate=16000", (string?)audio["mimeType"]);
        Assert.Equal(pcm, Convert.FromBase64String((string)audio["data"]!));
    }

    [Fact]
    public void ActivityStart_and_ActivityEnd_send_empty_markers()
    {
        Assert.True(JToken.DeepEquals(JObject.Parse(LiveMessages.ActivityStart()), JObject.Parse("""{"realtimeInput":{"activityStart":{}}}""")));
        Assert.True(JToken.DeepEquals(JObject.Parse(LiveMessages.ActivityEnd()), JObject.Parse("""{"realtimeInput":{"activityEnd":{}}}""")));
    }

    [Fact]
    public void Turns_sends_text_and_an_inline_image_part()
    {
        var turns = new[]
        {
            new ContextTurn("user", "What is the slowest query?"),
            new ContextTurn("model", "Here it is.", new byte[] { 9, 9 }, "image/png"),
        };

        var json = LiveMessages.Turns(turns, turnComplete: true);

        var expected = JObject.Parse("""
            {
              "clientContent": {
                "turns": [
                  { "role": "user", "parts": [ { "text": "What is the slowest query?" } ] },
                  { "role": "model", "parts": [ { "text": "Here it is." }, { "inlineData": { "mimeType": "image/png", "data": "CQk=" } } ] }
                ],
                "turnComplete": true
              }
            }
            """);
        Assert.True(JToken.DeepEquals(JObject.Parse(json), expected));
    }

    [Fact]
    public void ToolResponse_builds_one_function_response_per_call()
    {
        var json = LiveMessages.ToolResponse(new[] { ("call-1", "find_objects", new JObject { ["objects"] = new JArray() }) });

        var expected = JObject.Parse("""{"toolResponse":{"functionResponses":[{"id":"call-1","name":"find_objects","response":{"objects":[]}}]}}""");
        Assert.True(JToken.DeepEquals(JObject.Parse(json), expected));
    }

    [Fact]
    public void Parse_of_audio_and_transcript_yields_AudioOut_then_OutputText_in_order()
    {
        var events = LiveMessages.Parse(Sample("server-audio-and-transcript.json"));

        var audio = Assert.IsType<AudioOut>(events[0]);
        Assert.Equal(new byte[] { 0, 1, 2 }, audio.Pcm24k);
        var text = Assert.IsType<OutputText>(events[1]);
        Assert.Equal("Here are the results.", text.Text);
        Assert.Equal(2, events.Count);
    }

    [Fact]
    public void Parse_of_a_tool_call_yields_its_id_name_and_args()
    {
        var events = LiveMessages.Parse("""{"toolCall":{"functionCalls":[{"id":"call-1","name":"find_objects","args":{"text":"booking"}}]}}""");

        var calls = Assert.IsType<ToolCalls>(Assert.Single(events));
        var call = Assert.Single(calls.Calls);
        Assert.Equal("call-1", call.Id);
        Assert.Equal("find_objects", call.Name);
        Assert.Equal("booking", (string?)call.Args["text"]);
    }

    [Fact]
    public void Parse_of_a_tool_call_without_args_yields_an_empty_object()
    {
        var events = LiveMessages.Parse("""{"toolCall":{"functionCalls":[{"id":"call-1","name":"ping"}]}}""");

        var call = Assert.Single(Assert.IsType<ToolCalls>(Assert.Single(events)).Calls);
        Assert.Empty(call.Args.Properties());
    }

    [Fact]
    public void Parse_of_a_tool_call_cancellation_yields_the_ids()
    {
        var events = LiveMessages.Parse("""{"toolCallCancellation":{"ids":["call-1","call-2"]}}""");

        var cancelled = Assert.IsType<ToolCallsCancelled>(Assert.Single(events));
        Assert.Equal(new[] { "call-1", "call-2" }, cancelled.Ids);
    }

    [Theory]
    [InlineData("10s", 10)]
    [InlineData("1.5s", 1.5)]
    public void Parse_of_goAway_reads_timeLeft_as_seconds(string timeLeft, double seconds)
    {
        var events = LiveMessages.Parse(new JObject { ["goAway"] = new JObject { ["timeLeft"] = timeLeft } }.ToString());

        var goAway = Assert.IsType<GoAway>(Assert.Single(events));
        Assert.Equal(TimeSpan.FromSeconds(seconds), goAway.TimeLeft);
    }

    [Fact]
    public void Parse_of_goAway_without_timeLeft_is_zero()
    {
        var events = LiveMessages.Parse("""{"goAway":{}}""");

        Assert.Equal(TimeSpan.Zero, Assert.IsType<GoAway>(Assert.Single(events)).TimeLeft);
    }

    [Fact]
    public void Parse_of_sessionResumptionUpdate_yields_the_handle_and_resumable()
    {
        var events = LiveMessages.Parse("""{"sessionResumptionUpdate":{"newHandle":"h1","resumable":true}}""");

        var resumption = Assert.IsType<Resumption>(Assert.Single(events));
        Assert.Equal("h1", resumption.Handle);
        Assert.True(resumption.Resumable);
    }

    [Fact]
    public void Parse_ignores_unknown_fields()
    {
        var events = LiveMessages.Parse("""{"setupComplete":{},"somethingNew":{"nested":[1,2,3]}}""");

        Assert.IsType<SetupComplete>(Assert.Single(events));
    }

    [Fact]
    public void Parse_of_malformed_json_yields_a_single_ServerError()
    {
        var events = LiveMessages.Parse("not json");

        Assert.IsType<ServerError>(Assert.Single(events));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("null")]
    public void Parse_of_a_non_object_top_level_token_yields_a_single_ServerError(string json)
    {
        var events = LiveMessages.Parse(json);

        Assert.IsType<ServerError>(Assert.Single(events));
    }

    [Fact]
    public void Parse_of_an_invalid_base64_part_between_valid_ones_yields_AudioOut_ServerError_AudioOut()
    {
        var json = """
            {
              "serverContent": {
                "modelTurn": {
                  "parts": [
                    { "inlineData": { "mimeType": "audio/pcm;rate=24000", "data": "AAEC" } },
                    { "inlineData": { "mimeType": "audio/pcm;rate=24000", "data": "not-base64!" } },
                    { "inlineData": { "mimeType": "audio/pcm;rate=24000", "data": "AAEC" } }
                  ]
                }
              }
            }
            """;

        var events = LiveMessages.Parse(json);

        Assert.Equal(new[] { typeof(AudioOut), typeof(ServerError), typeof(AudioOut) }, events.Select(e => e.GetType()));
    }

    [Fact]
    public void Parse_of_functionCalls_that_is_not_an_array_yields_a_ServerError_without_throwing()
    {
        var events = LiveMessages.Parse("""{"toolCall":{"functionCalls":5}}""");

        Assert.IsType<ServerError>(Assert.Single(events));
    }

    [Fact]
    public void Parse_of_a_tool_call_cancellation_with_non_string_ids_yields_a_ServerError_without_throwing()
    {
        var events = LiveMessages.Parse("""{"toolCallCancellation":{"ids":[{"nested":true}]}}""");

        Assert.IsType<ServerError>(Assert.Single(events));
    }

    [Fact]
    public void Parse_of_a_top_level_error_yields_a_single_ServerError()
    {
        var events = LiveMessages.Parse("""{"error":{"code":400,"message":"Invalid API key"}}""");

        var error = Assert.IsType<ServerError>(Assert.Single(events));
        Assert.Equal("Invalid API key", error.Message);
    }

    [Fact]
    public void Parse_orders_every_event_kind_when_several_are_present()
    {
        var json = """
            {
              "setupComplete": {},
              "sessionResumptionUpdate": { "newHandle": "h1", "resumable": true },
              "goAway": { "timeLeft": "10s" },
              "toolCall": { "functionCalls": [ { "id": "call-1", "name": "ping" } ] },
              "toolCallCancellation": { "ids": ["call-2"] },
              "serverContent": {
                "inputTranscription": { "text": "hello" },
                "modelTurn": { "parts": [ { "inlineData": { "mimeType": "audio/pcm;rate=24000", "data": "AAEC" } } ] },
                "outputTranscription": { "text": "hi" },
                "interrupted": true,
                "turnComplete": true
              }
            }
            """;

        var events = LiveMessages.Parse(json);

        Assert.Equal(
            new[] { typeof(SetupComplete), typeof(Resumption), typeof(GoAway), typeof(ToolCalls), typeof(ToolCallsCancelled), typeof(InputText), typeof(AudioOut), typeof(OutputText), typeof(Interrupted), typeof(TurnComplete) },
            events.Select(e => e.GetType()));
    }
}
