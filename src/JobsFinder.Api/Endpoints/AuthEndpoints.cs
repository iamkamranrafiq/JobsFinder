using System.Security.Claims;
using JobsFinder.Api.Auth;
using JobsFinder.Api.ErrorHandling;
using JobsFinder.Application.Auth;

namespace JobsFinder.Api.Endpoints;

internal static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");

        // F1.1-AC1: creates the account and its tenant and signs the user in.
        group.MapPost("/register", async (RegisterUserCommand command, RegisterUserHandler handler, HttpContext http, CancellationToken ct) =>
                (await handler.HandleAsync(command, ct)).ToHttpResult(session => SignedIn(http, session, StatusCodes.Status201Created)))
            .AllowAnonymous()
            .WithName("Register")
            .Produces<AuthResultDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/login", async (LoginUserCommand command, LoginUserHandler handler, HttpContext http, CancellationToken ct) =>
                (await handler.HandleAsync(command, ct)).ToHttpResult(session => SignedIn(http, session, StatusCodes.Status200OK)))
            .AllowAnonymous()
            .WithName("Login")
            .Produces<AuthResultDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        // F1.1-AC4 / AC5: the refresh token comes from the cookie only, so an expired access token does not matter.
        group.MapPost("/refresh", async (RefreshSessionHandler handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (!RefreshTokenCookie.HasClientHeader(http.Request))
                {
                    return RefreshTokenCookie.ClientHeaderRequired.ToProblem(StatusCodes.Status400BadRequest);
                }

                var token = RefreshTokenCookie.Read(http.Request);
                var result = token is null
                    ? AuthErrors.SessionExpired
                    : await handler.HandleAsync(new RefreshSessionCommand(token), ct);
                if (!result.IsSuccess)
                {
                    RefreshTokenCookie.Delete(http.Response);
                }

                return result.ToHttpResult(session => SignedIn(http, session, StatusCodes.Status200OK));
            })
            .AllowAnonymous()
            .WithName("RefreshSession")
            .Produces<AuthResultDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        // Requires sign-in (fallback policy). Revokes this device's session and drops its refresh cookie.
        group.MapPost("/logout", async (ClaimsPrincipal user, LogoutUserHandler handler, HttpContext http, CancellationToken ct) =>
            {
                if (Guid.TryParse(user.FindFirstValue(AuthClaims.UserId), out var userId)
                    && Guid.TryParse(user.FindFirstValue(AuthClaims.SessionId), out var sessionId))
                {
                    await handler.HandleAsync(userId, sessionId, ct);
                }

                RefreshTokenCookie.Delete(http.Response);
                return Results.NoContent();
            })
            .WithName("Logout")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        return app;
    }

    // The access token goes in the body and the refresh token in the httpOnly cookie; neither may be cached.
    private static IResult SignedIn(HttpContext http, SignedInSession session, int statusCode)
    {
        http.Response.Headers.CacheControl = "no-store";
        RefreshTokenCookie.Append(http.Response, session.RefreshToken);
        return Results.Json(session.Body, statusCode: statusCode);
    }
}
