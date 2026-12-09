using System.Security.Claims;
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
                (await handler.HandleAsync(command, ct)).ToHttpResult(result =>
                {
                    http.Response.Headers.CacheControl = "no-store";
                    return Results.Json(result, statusCode: StatusCodes.Status201Created);
                }))
            .AllowAnonymous()
            .WithName("Register")
            .Produces<AuthResultDto>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/login", async (LoginUserCommand command, LoginUserHandler handler, HttpContext http, CancellationToken ct) =>
                (await handler.HandleAsync(command, ct)).ToHttpResult(result =>
                {
                    http.Response.Headers.CacheControl = "no-store";
                    return Results.Ok(result);
                }))
            .AllowAnonymous()
            .WithName("Login")
            .Produces<AuthResultDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        // Requires sign-in (fallback policy). The client discards its token; refresh tokens are revoked in JF-22.
        group.MapPost("/logout", (ClaimsPrincipal user, LogoutUserHandler handler) =>
            {
                if (Guid.TryParse(user.FindFirstValue(AuthClaims.UserId), out var userId))
                {
                    handler.Handle(userId);
                }

                return Results.NoContent();
            })
            .WithName("Logout")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        return app;
    }
}
