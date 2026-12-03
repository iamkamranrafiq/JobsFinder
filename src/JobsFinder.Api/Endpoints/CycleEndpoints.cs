using JobsFinder.Api.ErrorHandling;
using JobsFinder.Application.Cycles;

namespace JobsFinder.Api.Endpoints;

internal static class CycleEndpoints
{
    public static IEndpointRouteBuilder MapCycleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cycles").WithTags("Cycles");

        // F0.4-BR1: only queues the cycle; the worker host runs it. The JSON body is required, which forces a CORS
        // preflight, so another site cannot start a cycle from the user's browser.
        group.MapPost("/run", async (StartCycleCommand command, StartCycleHandler handler, CancellationToken ct) =>
                (await handler.HandleAsync(command, ct))
                    .ToHttpResult(cycle => Results.Accepted($"/api/cycles/{cycle.Id}", cycle)))
            .WithName("RunCycle")
            .Produces<CycleDto>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        // What the page polls (SignalR is F4.3).
        group.MapGet("/{id:guid}", async (Guid id, GetCycleHandler handler, CancellationToken ct) =>
                (await handler.HandleAsync(id, ct)).ToHttpResult(Results.Ok))
            .WithName("GetCycle")
            .Produces<CycleDto>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        // F0.4-AC1: personal data, so it is never cached.
        group.MapGet("/{id:guid}/screenshots/{step:int}", async (Guid id, int step, HttpContext http, GetCycleScreenshotHandler handler, CancellationToken ct) =>
                (await handler.HandleAsync(id, step, ct)).ToHttpResult(screenshot =>
                {
                    http.Response.Headers.CacheControl = "no-store";
                    http.Response.Headers.XContentTypeOptions = "nosniff";
                    return Results.File(screenshot.Content, screenshot.ContentType);
                }))
            .WithName("GetCycleScreenshot")
            .Produces(StatusCodes.Status200OK, contentType: "image/jpeg")
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }
}
