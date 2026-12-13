using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace JobsFinder.Api.RateLimiting;

/// <summary>F1.1-BR4 limits, from configuration section <c>RateLimiting:Auth</c>.</summary>
internal sealed class AuthRateLimitOptions
{
    public const string SectionName = "RateLimiting:Auth";

    /// <summary>Requests allowed per client IP, per auth endpoint, per window.</summary>
    public int PermitLimit { get; set; } = 10;

    public int WindowSeconds { get; set; } = 60;
}

/// <summary>
/// F1.1-BR4: each auth endpoint (register, login, refresh, logout, mfa/*) accepts 10 requests per minute per client IP. The
/// 11th in a window gets 429 problem details with <c>code: "auth_rate_limited"</c> and a <c>Retry-After</c> header.
/// The limit can be raised through configuration (integration tests do), but never switched off.
/// </summary>
internal static partial class AuthRateLimit
{
    public const string PolicyName = "auth";
    public const string RateLimitedCode = "auth_rate_limited";
    public const string RateLimitedTitle = "Too many attempts. Wait a minute and try again.";

    private const string LoggerCategory = "JobsFinder.Api.RateLimiting.AuthRateLimit";

    public static IServiceCollection AddAuthRateLimit(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AuthRateLimitOptions>()
            .Bind(configuration.GetSection(AuthRateLimitOptions.SectionName))
            .Validate(o => o.PermitLimit >= 1 && o.WindowSeconds >= 1, "RateLimiting:Auth needs PermitLimit >= 1 and WindowSeconds >= 1.")
            .ValidateOnStart();

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = WriteRejectionAsync;
            o.AddPolicy(PolicyName, Partition);
        });

        return services;
    }

    // One fixed window per client IP and auth endpoint, so failed sign-ins cannot block the same user's refresh or
    // sign-out. The route pattern (not the raw path) is the key, so a differently-cased path is the same bucket.
    private static RateLimitPartition<string> Partition(HttpContext http)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<AuthRateLimitOptions>>().Value;
        var ip = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var endpoint = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? http.Request.Path.Value ?? string.Empty;

        return RateLimitPartition.GetFixedWindowLimiter(
            $"{ip}|{endpoint.ToUpperInvariant()}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.PermitLimit,
                Window = TimeSpan.FromSeconds(options.WindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true,
            });
    }

    private static async ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken cancellationToken)
    {
        var http = context.HttpContext;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // The endpoint only: the client IP is personal data and stays out of the logs.
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
        LogRateLimited(logger, http.Request.Path.Value ?? string.Empty);

        var problemDetails = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problemDetails.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = RateLimitedTitle,
                Extensions = { ["code"] = RateLimitedCode },
            },
        });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth: rate limit hit on {Endpoint}")]
    private static partial void LogRateLimited(ILogger logger, string endpoint);
}
