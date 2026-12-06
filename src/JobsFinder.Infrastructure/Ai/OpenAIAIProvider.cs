using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using JobsFinder.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Infrastructure.Ai;

/// <summary>
/// Calls the OpenAI Chat Completions API with strict structured outputs: the requested JSON schema is sent as
/// <c>response_format.json_schema</c> with <c>strict: true</c>, so the message content is the structured result.
/// The key travels only in the per-request <c>Authorization</c> header (never in the URL). Prompts, inputs,
/// outputs, response bodies, provider error messages and the key are never logged.
/// </summary>
internal sealed partial class OpenAIAIProvider(
    HttpClient http,
    AIOptions options,
    ILogger<OpenAIAIProvider> logger) : IAIProvider
{
    /// <summary>Upper bound on how much of an error body is read to find <c>error.code</c>.</summary>
    internal const int MaxErrorBodyBytes = 16 * 1024;

    /// <summary>Finish reasons after which the message content is not a complete answer.</summary>
    private static readonly HashSet<string> UnusableFinishReasons = new(StringComparer.Ordinal)
    {
        "length", "content_filter",
    };

    public async Task<string> CompleteJsonAsync(AIJsonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var openAI = options.OpenAI;
        if (string.IsNullOrWhiteSpace(openAI.ApiKey))
        {
            // JF-176-AC2: no silent fallback to another provider.
            LogKeyMissing(logger);
            throw new AIProviderException("The AI provider is not configured.");
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        {
            Content = JsonContent.Create(BuildBody(request, openAI)),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", openAI.ApiKey);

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
                var errorCode = await ReadErrorCodeAsync(response.Content, cancellationToken);
                LogProviderError(logger, status, ClassifyError(response.StatusCode, errorCode));
                throw new AIProviderException($"The AI provider returned HTTP {status}.");
            }

            try
            {
                using var json = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);

                return ExtractContent(json.RootElement);
            }
            catch (JsonException e)
            {
                LogCallFailed(logger, "InvalidResponse");
                throw new AIProviderException("The AI provider returned an unreadable response.", e);
            }
        }
    }

    internal static JsonObject BuildBody(AIJsonRequest request, OpenAIOptions openAI)
    {
        var body = new JsonObject
        {
            ["model"] = openAI.Model,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = request.UserContent }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject
                {
                    ["name"] = request.SchemaName,
                    ["strict"] = true,
                    ["schema"] = JsonNode.Parse(request.JsonSchema),
                },
            },
            ["max_completion_tokens"] = openAI.MaxTokens,
            ["store"] = false,
        };

        // No temperature: reasoning models reject anything but the default (D2).
        if (!string.IsNullOrWhiteSpace(openAI.ReasoningEffort))
        {
            body["reasoning_effort"] = openAI.ReasoningEffort;
        }

        return body;
    }

    /// <summary>
    /// Returns the first choice's message content, or an empty string when there is no complete answer
    /// (no choices or content, a refusal, or a truncated or filtered answer); the caller treats empty as invalid and retries.
    /// </summary>
    internal static string ExtractContent(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return string.Empty;
        }

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (choice.TryGetProperty("finish_reason", out var finish)
            && finish.ValueKind == JsonValueKind.String
            && UnusableFinishReasons.Contains(finish.GetString()!))
        {
            return string.Empty;
        }

        if (!choice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (message.TryGetProperty("refusal", out var refusal)
            && refusal.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(refusal.GetString()))
        {
            return string.Empty;
        }

        return message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
            ? content.GetString()!
            : string.Empty;
    }

    /// <summary>
    /// Maps only known OpenAI <c>error.code</c> values to fixed labels; anything else falls back to the status.
    /// The raw code, message and body are never returned, so nothing from the response reaches the log.
    /// </summary>
    internal static string ClassifyError(HttpStatusCode status, string? errorCode) => errorCode switch
    {
        "insufficient_quota" => "QuotaExceeded",
        "rate_limit_exceeded" => "RateLimited",
        "invalid_api_key" => "Unauthorized",
        _ => AIProviderHttp.ClassifyStatus(status),
    };

    /// <summary>Reads at most <see cref="MaxErrorBodyBytes"/> of an error body and returns <c>error.code</c>, or null.</summary>
    private static async Task<string?> ReadErrorCodeAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[MaxErrorBodyBytes];
            var length = 0;
            await using (var stream = await content.ReadAsStreamAsync(cancellationToken))
            {
                int read;
                while (length < buffer.Length
                    && (read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
                {
                    length += read;
                }
            }

            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String
                    ? code.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "OpenAI API returned HTTP {StatusCode} ({ErrorType})")]
    private static partial void LogProviderError(ILogger logger, int statusCode, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "OpenAI API call failed ({ErrorType})")]
    private static partial void LogCallFailed(ILogger logger, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "AI:Provider is OpenAI but AI:OpenAI:ApiKey is not set; CV parsing is unavailable.")]
    internal static partial void LogKeyMissing(ILogger logger);
}
