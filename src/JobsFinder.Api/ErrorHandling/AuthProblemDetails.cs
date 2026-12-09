using System.Security.Claims;
using JobsFinder.Application.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace JobsFinder.Api.ErrorHandling;

/// <summary>
/// F1.1-AC7: a request to a protected endpoint without a valid access token (missing, malformed, wrongly signed
/// or expired) gets 401 RFC 9457 problem details with <c>code: "unauthenticated"</c>. A token whose session was
/// signed out or revoked for refresh-token reuse (F1.1-AC5) is refused the same way.
/// </summary>
internal static class AuthProblemDetails
{
    public const string UnauthenticatedCode = "unauthenticated";
    public const string UnauthenticatedTitle = "Sign-in required.";

    /// <summary>
    /// The same 401 the bearer challenge writes, for an anonymous-capable endpoint that found no credentials of its
    /// own (sign-out with neither a valid access token nor a refresh cookie).
    /// </summary>
    public static IResult Unauthenticated(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Response.Headers.WWWAuthenticate = "Bearer";
        return Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: UnauthenticatedTitle,
            extensions: new Dictionary<string, object?> { ["code"] = UnauthenticatedCode });
    }

    public static JwtBearerEvents CreateEvents() => new()
    {
        OnTokenValidated = CheckSessionAsync,
        OnChallenge = WriteChallengeAsync,
    };

    // One indexed lookup per authenticated request: sign-out and reuse revocation take effect at once.
    private static async Task CheckSessionAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        if (!Guid.TryParse(principal?.FindFirstValue(AuthClaims.UserId), out var userId)
            || !Guid.TryParse(principal.FindFirstValue(AuthClaims.SessionId), out var sessionId))
        {
            context.Fail("The access token names no session.");
            return;
        }

        var sessions = context.HttpContext.RequestServices.GetRequiredService<IsSessionActiveHandler>();
        if (!await sessions.HandleAsync(sessionId, userId, context.HttpContext.RequestAborted))
        {
            context.Fail("The session has ended.");
        }
    }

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
                Title = UnauthenticatedTitle,
                Extensions = { ["code"] = UnauthenticatedCode },
            },
        });
    }
}
