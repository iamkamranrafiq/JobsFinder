using System.Linq.Expressions;
using JobsFinder.Application.Common;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.Application.Cycles;

public static class CycleMappings
{
    /// <summary>The cycle on its own; the repository adds what belongs to its apply run.</summary>
    public static readonly Expression<Func<Cycle, CycleDto>> Projection = c => new CycleDto(
        c.Id,
        c.JobPostingId,
        c.Mode,
        c.Status,
        c.Stage,
        c.Reason,
        c.CreatedAt,
        c.StartedAt,
        c.CompletedAt,
        c.ApplyRunId,
        Array.Empty<int>(),
        Array.Empty<Domain.Applying.ApplyFieldResult>());

    private static readonly Func<Cycle, CycleDto> Compiled = Projection.Compile();

    public static CycleDto ToDto(this Cycle cycle)
    {
        ArgumentNullException.ThrowIfNull(cycle);
        return Compiled(cycle);
    }
}

public static class CycleErrors
{
    public static readonly Error CycleNotFound = Error.NotFound("cycle_not_found", "The cycle does not exist.");

    public static readonly Error ScreenshotNotFound = Error.NotFound("screenshot_not_found", "The cycle has no screenshot for this step.");
}
