using JobsFinder.Application.Applying;

namespace JobsFinder.Application.Tracking;

/// <summary>
/// Persists the application lifecycle (spec 3.9). Only agent-side states are tracked (Q5). Implemented in an outer
/// project (e.g. EfApplicationTracker); tests use fakes. It is storage, not a per-application step: when it throws, the
/// cycle fails as it would on any storage failure, and the items recorded so far stay recorded.
/// </summary>
public interface IApplicationTracker
{
    Task RecordAsync(ApplicationRecord record, CancellationToken cancellationToken);
}

/// <summary>One application as the loop left it.</summary>
/// <param name="CycleId">The cycle that produced it.</param>
/// <param name="TenantId">Whose application it is.</param>
/// <param name="Source">The posting's source.</param>
/// <param name="PostingExternalId">The posting's id at its source.</param>
/// <param name="ProfileId">The profile it used.</param>
/// <param name="ProfileVersion">The profile version it used (D9).</param>
/// <param name="MatchScore">The fit score, 0-100; null when scoring failed.</param>
/// <param name="Channel">The channel's name; null when no channel could handle the posting.</param>
/// <param name="Outcome">The channel outcome.</param>
/// <param name="HandOff">Why it went to the user, when it did.</param>
/// <param name="FailureCode">Why it failed, when <paramref name="Outcome"/> is <see cref="ChannelOutcome.Failed"/>; no PII.</param>
public sealed record ApplicationRecord(
    Guid CycleId,
    Guid TenantId,
    string Source,
    string PostingExternalId,
    Guid ProfileId,
    int ProfileVersion,
    int? MatchScore,
    string? Channel,
    ChannelOutcome Outcome,
    HandOffReason? HandOff,
    string? FailureCode = null);
