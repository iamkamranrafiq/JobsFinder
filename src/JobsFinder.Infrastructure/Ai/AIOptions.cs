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

    /// <summary>
    /// A generally available Flash-class model on the free tier (Google's replacement for the retired
    /// gemini-2.5-flash, checked 2026-12); override with AI:Gemini:Model.
    /// </summary>
    public string Model { get; set; } = "gemini-3.5-flash-lite";

    public int MaxTokens { get; set; } = 8192;

    /// <summary>Per-request timeout; the CV parse budget (55 s) still bounds the whole upload.</summary>
    public int TimeoutSeconds { get; set; } = 45;

    /// <summary>
    /// <c>thinkingConfig.thinkingBudget</c> (Gemini 2.5 models), sent only when set. Null, the default, sends no
    /// budget so the model's own default applies; Gemini 3.x models reject a budget they do not support.
    /// </summary>
    public int? ThinkingBudget { get; set; }

    /// <summary>
    /// <c>thinkingConfig.thinkingLevel</c> (Gemini 3.x models, e.g. <c>minimal</c>, <c>low</c>, <c>medium</c>,
    /// <c>high</c>), sent only when set. Null or blank, the default, leaves the model's own default.
    /// </summary>
    public string? ThinkingLevel { get; set; }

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
