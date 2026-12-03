using JobsFinder.Application.Common;

namespace JobsFinder.Application.Cycles;

/// <summary>What the page polls until the cycle is finished (F0.4; SignalR is F4.3).</summary>
public sealed class GetCycleHandler(ICycleRepository cycles)
{
    public async Task<Result<CycleDto>> HandleAsync(Guid id, CancellationToken cancellationToken) =>
        await cycles.GetAsync(id, cancellationToken) is { } cycle ? cycle : CycleErrors.CycleNotFound;
}

/// <summary>The filled-form screenshot of one step of the cycle's apply run (F0.4-AC1). Personal data.</summary>
public sealed class GetCycleScreenshotHandler(ICycleRepository cycles)
{
    public async Task<Result<CycleScreenshotDto>> HandleAsync(Guid id, int step, CancellationToken cancellationToken) =>
        await cycles.GetScreenshotAsync(id, step, cancellationToken) is { } screenshot
            ? screenshot
            : CycleErrors.ScreenshotNotFound;
}
