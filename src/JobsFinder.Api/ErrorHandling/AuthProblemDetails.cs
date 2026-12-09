using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace JobsFinder.Api.ErrorHandling;

/// <summary>
/// F1.1-AC7: a request to a protected endpoint without a valid access token (missing, malformed, wrongly signed
/// or expired) gets 401 RFC 9457 problem details with <c>code: "unauthenticated"</c>.
/// </summary>
internal static class AuthProblemDetails
{
    public const string UnauthenticatedCode = "unauthenticated";

    public static JwtBearerEvents CreateEvents() => new() { OnChallenge = WriteChallengeAsync };

    private static async Task WriteChallengeAsync(JwtBearerChallengeContext context)
    {
        context.HandleResponse();

        var http = context.HttpContext;
        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        http.Response.Headers.WWWAuthenticate = context.AuthenticateFailure is null
            ? "Bearer"
            : "Bearer error=\"invalid_token\"";

        var problemDetails = http.RequestServices.GetRequiredService<IProblemDetailsService>();
        await problemDetails.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status401Unauthorized,
                Title = "Sign-in required.",
                Extensions = { ["code"] = UnauthenticatedCode },
            },
        });
    }
}
