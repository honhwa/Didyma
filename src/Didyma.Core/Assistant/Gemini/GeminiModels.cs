using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>One model the API key can use.</summary>
/// <param name="Id">Without the <c>models/</c> prefix.</param>
public sealed record GeminiModel(string Id, string DisplayName, IReadOnlyList<string> Methods);

/// <summary>Lists the Gemini models an API key can use, and filters them for the voice and text pickers.</summary>
public static class GeminiModels
{
    private const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/models";

    /// <summary>GETs every page of the model list.</summary>
    /// <exception cref="GeminiException">Gemini answered with an error, or it could not be reached.</exception>
    public static async Task<IReadOnlyList<GeminiModel>> ListAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        var models = new List<GeminiModel>();
        string? pageToken = null;
        do
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint + "?pageSize=1000" + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)));
            request.Headers.Add("x-goog-api-key", apiKey);

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new GeminiException("Could not reach Gemini (proxy or network): " + ex.Message);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new GeminiException("Could not reach Gemini (proxy or network): " + ex.Message);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw GeminiError.FromResponse((int)response.StatusCode, Scrub(body, apiKey));

                var json = JObject.Parse(body);
                foreach (var model in (json["models"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    var name = (string?)model["name"] ?? "";
                    var id = name.StartsWith("models/", StringComparison.Ordinal) ? name.Substring("models/".Length) : name;
                    var methods = (model["supportedGenerationMethods"] as JArray ?? new JArray()).Select(m => (string)m!).ToList();
                    models.Add(new GeminiModel(id, (string?)model["displayName"] ?? id, methods));
                }

                pageToken = (string?)json["nextPageToken"];
            }
        } while (!string.IsNullOrEmpty(pageToken));

        return models;
    }

    /// <summary>Models the Live voice picker may offer: those supporting <c>bidiGenerateContent</c>.</summary>
    public static IReadOnlyList<GeminiModel> ForVoice(IEnumerable<GeminiModel> models) =>
        Sorted(models.Where(m => m.Methods.Contains("bidiGenerateContent")));

    /// <summary>Models the text picker may offer: those supporting <c>generateContent</c>, excluding embedding, image, TTS, transcription and AQA models.</summary>
    public static IReadOnlyList<GeminiModel> ForText(IEnumerable<GeminiModel> models) =>
        Sorted(models.Where(m => m.Methods.Contains("generateContent") && !ExcludedFromText.Any(x => m.Id.Contains(x))));

    private static readonly string[] ExcludedFromText = { "embedding", "-image", "-tts", "transcribe", "aqa" };

    private static IReadOnlyList<GeminiModel> Sorted(IEnumerable<GeminiModel> models) =>
        models.OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Removes the API key, in case Gemini ever echoes it back in an error body.</summary>
    private static string Scrub(string body, string apiKey) => body.Replace(apiKey, "***");
}
