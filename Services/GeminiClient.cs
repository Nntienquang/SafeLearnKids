using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace SafeLearnKids.Web.Services;

// A failed call to Google's Gemini API. RateLimited is true for HTTP 429 (quota) and 503 (overloaded), like AnthropicRateLimitException.
public sealed class GeminiException(string message, bool rateLimited) : Exception(message)
{
    public bool RateLimited { get; } = rateLimited;
}

// The answer text (JSON when a schema is given) and the model version that produced it.
public record GeminiReply(string Text, string Model);

// Calls Gemini's generateContent REST endpoint with a system instruction, one user prompt and a JSON schema for the answer.
// Used instead of the Anthropic SDK when Ai:Provider is "Gemini", or when it is empty and the key is not an Anthropic "sk-ant-" key.
public sealed class GeminiClient(HttpClient http, IOptions<AiOptions> options)
{
    public const string ClientName = "gemini";
    private const string DefaultBaseUrl = "https://generativelanguage.googleapis.com";
    private const int MaxAttempts = 3;
    private static readonly TimeSpan MaxRetryWait = TimeSpan.FromSeconds(10);

    // Returns null when Gemini stops without a usable answer (safety block, token limit, empty reply).
    // On the free tier each model has its own small quota, so when the main model answers 429/503 the call moves on
    // to Ai:FallbackModel (if set) before giving up.
    // settings: a parent's own key (AiOptions.WithKey); null uses the system key from configuration.
    public async Task<GeminiReply?> GenerateJsonAsync(string system, string prompt, Dictionary<string, JsonElement> schema, CancellationToken cancellationToken, AiOptions? settings = null)
    {
        settings ??= options.Value;
        var models = new[] { settings.ModelFor(AiProvider.Gemini), settings.FallbackModel?.Trim() }
            .Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        for (var index = 0; ; index++)
        {
            try
            {
                return await GenerateWithAsync(settings, models[index]!, system, prompt, schema, cancellationToken);
            }
            catch (GeminiException error) when (error.RateLimited && index + 1 < models.Count)
            {
                // Busy or out of quota: try the next model.
            }
        }
    }

    private async Task<GeminiReply?> GenerateWithAsync(AiOptions settings, string model, string system, string prompt, Dictionary<string, JsonElement> schema, CancellationToken cancellationToken)
    {
        var baseUrl = settings.BaseUrlFor(AiProvider.Gemini)?.TrimEnd('/') ?? DefaultBaseUrl;
        var generation = new Dictionary<string, object>
        {
            ["responseMimeType"] = "application/json",
            ["responseJsonSchema"] = schema,
            ["maxOutputTokens"] = 8192
        };
        // Gemini 3 models think at "high" by default, which makes an admin wait; these short tasks do well at "low".
        // Older models (gemini-2.x) do not take thinkingLevel, so it is only sent to newer ones.
        if (!model.StartsWith("gemini-1", StringComparison.OrdinalIgnoreCase) && !model.StartsWith("gemini-2", StringComparison.OrdinalIgnoreCase))
            generation["thinkingConfig"] = new { thinkingLevel = "low" };
        var body = JsonSerializer.Serialize(new
        {
            systemInstruction = new { parts = new[] { new { text = system } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = prompt } } } },
            generationConfig = generation
        });
        // 429 (quota) and 503 (model overloaded, common on the free tier) both mean "try again later".
        // Only 503 is retried: a retry after 429 would spend more of a free tier's few requests per minute and per day.
        string text;
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            // The key goes in a header, never in the URL, so it does not end up in logs.
            request.Headers.Add("x-goog-api-key", settings.ApiKey);
            using var response = await http.SendAsync(request, cancellationToken);
            text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode) break;
            var busy = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < MaxAttempts)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                if (wait <= MaxRetryWait)
                {
                    await Task.Delay(wait, cancellationToken);
                    continue;
                }
            }
            throw new GeminiException($"Gemini returned {(int)response.StatusCode} for {model}: {ErrorMessage(text)}", busy);
        }

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        // Every level is checked: a reply of another shape is a provider fault to report, never a crash (FIX-02).
        if (root.ValueKind != JsonValueKind.Object) throw new GeminiException($"Gemini sent an unexpected reply for {model}.", false);
        var answered = root.TryGetProperty("modelVersion", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString()! : model;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0) return null;
        var first = candidates[0];
        if (first.ValueKind != JsonValueKind.Object) return null;
        var finish = first.TryGetProperty("finishReason", out var reason) && reason.ValueKind != JsonValueKind.Null ? reason.ToString() : null;
        if (finish is not (null or "STOP")) return null;
        if (!first.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object || !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
        var output = string.Concat(parts.EnumerateArray()
            .Where(part => part.ValueKind == JsonValueKind.Object && !(part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
            .Select(part => part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : ""));
        output = StripFence(output.Trim());
        return output.Length == 0 ? null : new GeminiReply(output, answered);
    }

    // Now and then the JSON comes wrapped in a ```json ... ``` block even in JSON mode; the callers expect bare JSON.
    private static string StripFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal)) return text;
        var start = text.IndexOf('\n');
        var end = text.LastIndexOf("```", StringComparison.Ordinal);
        return start < 0 || end <= start ? text : text[(start + 1)..end].Trim();
    }

    // Google puts a readable reason in error.message; it never contains the key.
    private static string ErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return message.GetString()!;
        }
        catch (JsonException) { }
        return body.Length <= 300 ? body : body[..300];
    }
}
