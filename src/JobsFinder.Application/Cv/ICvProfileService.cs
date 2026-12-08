namespace JobsFinder.Application.Cv;

/// <summary>
/// Parses a CV into a structured profile and keeps it current (spec 3.9). The agent loop reads the tenant's active
/// profile through it. Implemented in an outer project; tests use fakes.
/// </summary>
public interface ICvProfileService
{
    /// <summary>The tenant's active profile version (D9: one active CV per user), or null when there is none.</summary>
    Task<CandidateProfileSnapshot?> GetActiveProfileAsync(Guid tenantId, CancellationToken cancellationToken);
}

/// <summary>One version of a candidate profile, as the loop uses it. Each application records the version it used (D9).</summary>
public sealed record CandidateProfileSnapshot(Guid ProfileId, int Version, CandidateProfileDataDto Data);
