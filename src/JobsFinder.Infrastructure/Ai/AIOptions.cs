namespace JobsFinder.Infrastructure.Ai;

public enum AIProviderKind
{
    /// <summary>Local deterministic stub; the default when no API key is configured.</summary>
    Stub,

    /// <summary>Anthropic Messages API; requires <see cref="AnthropicOptions.ApiKey"/>.</summary>
    Anthropic,

    /// <summary>Google Gemini API; requires <see cref="GeminiOptions.ApiKey"/>. Only chosen explicitly, never by default.</summary>
    Gemini,

    /// <summary>OpenAI Chat Completions API; requires <see cref="OpenAIOptions.ApiKey"/>. Only chosen explicitly, never by default.</summary>
    OpenAI,
}

/// <summary>Bound from the "AI" configuration section. The API key comes from user-secrets or env vars only.</summary>
public sealed class AIOptions
{
    public const string SectionName = "AI";

    /// <summary>Null means: Anthropic when a key is configured, otherwise Stub.</summary>
    public AIProviderKind? Provider { get; set; }

    public AnthropicOptions Anthropic { get; set; } = new();

    public GeminiOptions Gemini { get; set; } = new();

    public OpenAIOptions OpenAI { get; set; } = new();

    public AIProviderKind ResolveProvider() =>
        Provider ?? (string.IsNullOrWhiteSpace(Anthropic.ApiKey) ? AIProviderKind.Stub : AIProviderKind.Anthropic);
}

public sealed class AnthropicOptions
{
    public Uri BaseUrl { get; set; } = new("https://api.anthropic.com/");

    public string? ApiKey { get; set; }

    public string Model { get; set; } = "claude-sonnet-4-5";

    public int MaxTokens { get; set; } = 8192;

    /// <summary>Per-request timeout; the CV parse budget (55 s) still bounds the whole upload.</summary>
    public int TimeoutSeconds { get; set; } = 45;
}

public sealed class GeminiOptions
{
    /// <summary>The only host the Gemini adapter may call (egress allow-list, checked at startup).</summary>
    public const string AllowedHost = "generativelanguage.googleapis.com";

    public Uri BaseUrl { get; set; } = new("https://" + AllowedHost + "/");

    public string? ApiKey { get; set; }

    /// <summary>A Flash-class model on the free tier; override with AI:Gemini:Model.</summary>
    public string Model { get; set; } = "gemini-2.5-flash";

    public int MaxTokens { get; set; } = 8192;

    /// <summary>Per-request timeout; the CV parse budget (55 s) still bounds the whole upload.</summary>
    public int TimeoutSeconds { get; set; } = 45;

    /// <summary>Thinking tokens per call; 0 turns thinking off for speed. Null leaves the model default.</summary>
    public int? ThinkingBudget { get; set; } = 0;

    /// <summary>True when <see cref="BaseUrl"/> is https on <see cref="AllowedHost"/>.</summary>
    public bool IsAllowedEndpoint() => AIProviderHttp.IsAllowedEndpoint(BaseUrl, AllowedHost);
}

public sealed class OpenAIOptions
{
    /// <summary>The only host the OpenAI adapter may call (egress allow-list, checked at startup).</summary>
    public const string AllowedHost = "api.openai.com";

    public Uri BaseUrl { get; set; } = new("https://" + AllowedHost + "/");

    public string? ApiKey { get; set; }

    /// <summary>A fast, non-reasoning model with strict structured outputs; override with AI:OpenAI:Model.</summary>
    public string Model { get; set; } = "gpt-4.1-mini";

    public int MaxTokens { get; set; } = 8192;

    /// <summary>Per-request timeout; the CV parse budget (55 s) still bounds the whole upload.</summary>
    public int TimeoutSeconds { get; set; } = 45;

    /// <summary>
    /// Sent as <c>reasoning_effort</c> only when set (for reasoning models such as gpt-5 or o-series).
    /// Null leaves it out, which non-reasoning models require.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>True when <see cref="BaseUrl"/> is https on <see cref="AllowedHost"/>.</summary>
    public bool IsAllowedEndpoint() => AIProviderHttp.IsAllowedEndpoint(BaseUrl, AllowedHost);
}
