using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Didyma.Core.Assistant.Gemini;

/// <summary>A user-facing error from the Gemini REST API (text chat or the model list).</summary>
public sealed class GeminiException : Exception
{
    /// <summary>The HTTP status Gemini answered with, or null for a network failure that never reached it.</summary>
    public int? Status { get; }

    public GeminiException(string message, int? status = null)
        : base(message)
    {
        Status = status;
    }
}

/// <summary>Turns a Gemini REST error response into a <see cref="GeminiException"/> with a user-facing message.</summary>
public static class GeminiError
{
    /// <summary>
    /// Builds the exception for a non-2xx response. 429 always reads as a quota error; 400/401/403/404 as a
    /// refused key or model; anything else as a generic failure. <paramref name="body"/> must already have the
    /// API key scrubbed, in case Gemini ever echoes it back.
    /// </summary>
    public static GeminiException FromResponse(int status, string body)
    {
        if (status == 429) return new GeminiException("Gemini's limit for this key was reached; try again in a minute or use a billed key.", status);

        var message = ErrorMessage(body) ?? StatusText(status);
        return status is 400 or 401 or 403 or 404
            ? new GeminiException("Gemini refused the key or the model: " + message, status)
            : new GeminiException($"Gemini failed ({status}): " + message, status);
    }

    private static string? ErrorMessage(string body)
    {
        try
        {
            return (string?)JObject.Parse(body)["error"]?["message"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string StatusText(int status) => status switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        _ => status.ToString(CultureInfo.InvariantCulture),
    };
}

/// <summary>HTTP request helpers shared by <see cref="TextChat"/> and <see cref="GeminiModels"/>.</summary>
internal static class GeminiHttp
{
    /// <summary>Sends the request; a network failure becomes a <see cref="GeminiException"/>, but a caller-driven cancellation still throws its own <see cref="OperationCanceledException"/>.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, completionOption, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new GeminiException("Could not reach Gemini (proxy or network): " + ex.Message);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GeminiException("Could not reach Gemini (proxy or network): " + ex.Message);
        }
    }

    /// <summary>Removes the API key, in case Gemini ever echoes it back in a response body.</summary>
    public static string Scrub(string text, string apiKey) => text.Replace(apiKey, "***");
}
