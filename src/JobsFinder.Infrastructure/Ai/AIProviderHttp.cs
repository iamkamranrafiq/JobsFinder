using System.Net;

namespace JobsFinder.Infrastructure.Ai;

/// <summary>HTTP helpers shared by the HTTP-based AI adapters (Gemini, OpenAI).</summary>
internal static class AIProviderHttp
{
    /// <summary>A fixed, secret-free label for a failed status code, safe to log.</summary>
    public static string ClassifyStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.TooManyRequests => "RateLimited",
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Unauthorized",
        HttpStatusCode.BadRequest => "BadRequest",
        >= HttpStatusCode.InternalServerError => "ServerError",
        _ => "Other",
    };

    /// <summary>True when <paramref name="baseUrl"/> is https on exactly <paramref name="allowedHost"/> (egress allow-list).</summary>
    public static bool IsAllowedEndpoint(Uri baseUrl, string allowedHost) =>
        baseUrl.Scheme == Uri.UriSchemeHttps
        && string.Equals(baseUrl.Host, allowedHost, StringComparison.OrdinalIgnoreCase);
}
