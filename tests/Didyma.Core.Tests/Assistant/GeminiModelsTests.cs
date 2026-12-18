using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Didyma.Core.Assistant.Gemini;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Didyma.Core.Tests.Assistant;

public class GeminiModelsTests
{
    private const string ApiKey = "AIzaSyTest+Key/0123456789=";

    private const string Page1 = """
        {
          "models": [
            {"name":"models/gemini-3.8-flash","displayName":"Gemini 3.8 Flash","supportedGenerationMethods":["generateContent","countTokens"]},
            {"name":"models/gemini-3.8-live","displayName":"Gemini 3.8 Live","supportedGenerationMethods":["bidiGenerateContent"]},
            {"name":"models/text-embedding-004","displayName":"Text Embedding 004","supportedGenerationMethods":["embedContent"]}
          ],
          "nextPageToken": "page2"
        }
        """;

    private const string Page2 = """
        {
          "models": [
            {"name":"models/gemini-3.1-flash-image","displayName":"Gemini 3.1 Flash Image","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-3.8-flash-tts","displayName":"Gemini 3.8 Flash TTS","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-3.5-transcribe","displayName":"Gemini 3.5 Transcribe","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-4-neon","displayName":"Gemini 4 Neon","supportedGenerationMethods":["generateContent"]}
          ]
        }
        """;

    [Fact]
    public async Task ListAsync_follows_two_pages_and_strips_the_models_prefix()
    {
        var (http, handler) = NewClient();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page1));
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page2));

        var models = await GeminiModels.ListAsync(http, ApiKey, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("pageToken=page2", handler.Requests[1].Uri.ToString());
        Assert.Equal(7, models.Count);
        Assert.Contains(models, m => m.Id == "gemini-3.8-flash");
        Assert.DoesNotContain(models, m => m.Id.StartsWith("models/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ForVoice_keeps_only_the_bidi_model()
    {
        var (http, handler) = NewClient();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page1));
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page2));
        var models = await GeminiModels.ListAsync(http, ApiKey, CancellationToken.None);

        var voice = GeminiModels.ForVoice(models);

        Assert.Equal(new[] { "gemini-3.8-live" }, voice.Select(m => m.Id));
    }

    [Fact]
    public async Task ForText_drops_embedding_image_tts_and_transcribe_models_and_keeps_new_families()
    {
        var (http, handler) = NewClient();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page1));
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, Page2));
        var models = await GeminiModels.ListAsync(http, ApiKey, CancellationToken.None);

        var text = GeminiModels.ForText(models);

        Assert.Equal(new[] { "gemini-3.8-flash", "gemini-4-neon" }, text.Select(m => m.Id).OrderBy(id => id));
    }

    [Fact]
    public async Task The_key_is_in_the_header_and_in_no_request_uri()
    {
        var (http, handler) = NewClient();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.OK, """{"models":[]}"""));

        await GeminiModels.ListAsync(http, ApiKey, CancellationToken.None);

        Assert.Equal(ApiKey, handler.Requests[0].Headers["x-goog-api-key"]);
        Assert.DoesNotContain(ApiKey, handler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task A_403_response_reports_the_bodys_message()
    {
        var (http, handler) = NewClient();
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.Forbidden, """{"error":{"code":403,"message":"Permission denied"}}"""));

        var error = await Assert.ThrowsAsync<GeminiException>(() => GeminiModels.ListAsync(http, ApiKey, CancellationToken.None));

        Assert.Equal("Gemini refused the key or the model: Permission denied", error.Message);
    }

    [Fact]
    public async Task A_key_echoed_in_an_error_body_is_scrubbed()
    {
        var (http, handler) = NewClient();
        var errorBody = new JObject { ["error"] = new JObject { ["code"] = 403, ["message"] = "Key " + ApiKey + " is invalid" } }.ToString(Newtonsoft.Json.Formatting.None);
        handler.Enqueue(FakeHandler.Json(HttpStatusCode.Forbidden, errorBody));

        var error = await Assert.ThrowsAsync<GeminiException>(() => GeminiModels.ListAsync(http, ApiKey, CancellationToken.None));

        Assert.DoesNotContain(ApiKey, error.Message);
        Assert.Contains("***", error.Message);
    }

    [Fact]
    public void ForVoice_and_ForText_order_by_DisplayName_ignoring_case()
    {
        var models = new[]
        {
            new GeminiModel("gamma", "banana", new[] { "bidiGenerateContent", "generateContent" }),
            new GeminiModel("alpha", "Cherry", new[] { "bidiGenerateContent", "generateContent" }),
            new GeminiModel("beta", "apple", new[] { "bidiGenerateContent", "generateContent" }),
        };

        // Case-sensitive ordinal order would be "Cherry", "apple", "banana" (uppercase sorts first); ignoring case it is alphabetical.
        Assert.Equal(new[] { "apple", "banana", "Cherry" }, GeminiModels.ForVoice(models).Select(m => m.DisplayName));
        Assert.Equal(new[] { "apple", "banana", "Cherry" }, GeminiModels.ForText(models).Select(m => m.DisplayName));
    }

    [Fact]
    public void Format_joins_the_display_name_and_the_id()
    {
        var model = new GeminiModel("gemini-3.8-flash", "Gemini 3.8 Flash", Array.Empty<string>());

        Assert.Equal("Gemini 3.8 Flash · gemini-3.8-flash", GeminiModels.Format(model));
    }

    [Fact]
    public void ParseId_takes_the_part_after_the_last_separator()
    {
        Assert.Equal("gemini-3.8-flash", GeminiModels.ParseId("Gemini 3.8 Flash · gemini-3.8-flash"));
    }

    [Fact]
    public void ParseId_keeps_a_plain_id_as_is()
    {
        Assert.Equal("gemini-4-neon", GeminiModels.ParseId("gemini-4-neon"));
        Assert.Equal("gemini-4-neon", GeminiModels.ParseId("  gemini-4-neon  "));
    }

    private static (HttpClient Http, FakeHandler Handler) NewClient()
    {
        var handler = new FakeHandler();
        return (new HttpClient(handler), handler);
    }
}
