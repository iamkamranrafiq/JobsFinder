using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.Application.Cycles;

/// <summary>A cycle as the page polls it (F0.4). Screenshots are fetched one by one through their steps.</summary>
/// <param name="ScreenshotSteps">The steps of the apply run that have a screenshot, in order. Empty without a run.</param>
/// <param name="Fields">What happened to each form field: labels and references only, never a value.</param>
public sealed record CycleDto(
    Guid Id,
    Guid JobPostingId,
    CycleMode Mode,
    CycleStatus Status,
    CycleStage Stage,
    CycleReason? Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    Guid? ApplyRunId,
    IReadOnlyList<int> ScreenshotSteps,
    IReadOnlyList<ApplyFieldResult> Fields);

public sealed record CycleScreenshotDto(byte[] Content, string ContentType);
