using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobsFinder.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Infrastructure.Ai;

/// <summary>
/// Calls the Gemini generateContent API in JSON mode with the requested JSON schema as
/// <c>responseJsonSchema</c>, so the answer text is the structured result. The key travels only in the
/// <c>x-goog-api-key</c> header (never in the URL, which HTTP client logging records). Prompts, inputs,
/// outputs, response bodies and the key are never logged.
/// </summary>
internal sealed partial class GeminiAIProvider(
    HttpClient http,
    AIOptions options,
    ILogger<GeminiAIProvider> logger) : IAIProvider
{
    public const string ApiKeyHeader = "x-goog-api-key";

    /// <summary>Finish reasons after which the candidate's text is not a complete answer.</summary>
    private static readonly HashSet<string> UnusableFinishReasons = new(StringComparer.Ordinal)
    {
        "MAX_TOKENS", "SAFETY", "RECITATION", "LANGUAGE", "BLOCKLIST", "PROHIBITED_CONTENT", "SPII", "OTHER",
        "MALFORMED_FUNCTION_CALL",
    };

    public async Task<string> CompleteJsonAsync(AIJsonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var gemini = options.Gemini;
        if (string.IsNullOrWhiteSpace(gemini.ApiKey))
        {
            // JF-175-AC2: no silent fallback to another provider.
            LogKeyMissing(logger);
            throw new AIProviderException("The AI provider is not configured.");
        }

        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            $"v1beta/models/{Uri.EscapeDataString(gemini.Model)}:generateContent")
        {
            Content = JsonContent.Create(BuildBody(request, gemini)),
        };
        message.Headers.Add(ApiKeyHeader, gemini.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, cancellationToken);
        }
        catch (HttpRequestException e)
        {
            LogCallFailed(logger, "Transport");
            throw new AIProviderException("The AI provider could not be reached.", e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout elapsed (the caller did not cancel).
            LogCallFailed(logger, "Timeout");
            throw new AIProviderException("The AI provider timed out.", e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                LogProviderError(logger, status, AIProviderHttp.ClassifyStatus(response.StatusCode));
                throw new AIProviderException($"The AI provider returned HTTP {status}.");
            }

            try
            {
                using var json = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);

                return ExtractText(json.RootElement);
            }
            catch (JsonException e)
            {
                LogCallFailed(logger, "InvalidResponse");
                throw new AIProviderException("The AI provider returned an unreadable response.", e);
            }
        }
    }

    internal static JsonObject BuildBody(AIJsonRequest request, GeminiOptions gemini)
    {
        var generationConfig = new JsonObject
        {
            ["responseMimeType"] = "application/json",
            ["responseJsonSchema"] = JsonNode.Parse(request.JsonSchema),
            ["maxOutputTokens"] = gemini.MaxTokens,
            ["temperature"] = 0,
        };

        // JF-179-AC3: thinking settings are sent only when explicitly configured; by default the model decides.
        var thinkingConfig = new JsonObject();
        if (gemini.ThinkingBudget is { } thinkingBudget)
        {
            thinkingConfig["thinkingBudget"] = thinkingBudget;
        }

        if (!string.IsNullOrWhiteSpace(gemini.ThinkingLevel))
        {
            thinkingConfig["thinkingLevel"] = gemini.ThinkingLevel.Trim();
        }

        if (thinkingConfig.Count > 0)
        {
            generationConfig["thinkingConfig"] = thinkingConfig;
        }

        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.SystemPrompt }),
            },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.UserContent }),
            }),
            ["generationConfig"] = generationConfig,
        };
    }

    /// <summary>
    /// Returns the first candidate's answer text (thought parts skipped), or an empty string when the
    /// prompt was blocked or no complete answer exists; the caller treats empty as invalid and retries.
    /// </summary>
    internal static string ExtractText(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (root.TryGetProperty("promptFeedback", out var feedback)
            && feedback.ValueKind == JsonValueKind.Object
            && feedback.TryGetProperty("blockReason", out _))
        {
            return string.Empty;
        }

        if (!root.TryGetProperty("candidates", out var candidates)
            || candidates.ValueKind != JsonValueKind.Array
            || candidates.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var candidate = candidates[0];
        if (candidate.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (candidate.TryGetProperty("finishReason", out var finish)
            && finish.ValueKind == JsonValueKind.String
            && UnusableFinishReasons.Contains(finish.GetString()!))
        {
            return string.Empty;
        }

        if (!candidate.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("parts", out var parts)
            || parts.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object
                || (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True))
            {
                continue;
            }

            if (part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String)
            {
                text.Append(value.GetString());
            }
        }

        return text.ToString();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gemini API returned HTTP {StatusCode} ({ErrorType})")]
    private static partial void LogProviderError(ILogger logger, int statusCode, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Gemini API call failed ({ErrorType})")]
    private static partial void LogCallFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI:Provider is Gemini but AI:Gemini:ApiKey is not set; CV parsing is unavailable.")]
    internal static partial void LogKeyMissing(ILogger logger);
}
