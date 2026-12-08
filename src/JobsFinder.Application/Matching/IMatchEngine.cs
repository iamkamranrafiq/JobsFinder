using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Sourcing;

namespace JobsFinder.Application.Matching;

/// <summary>
/// Scores a job against the profile, with reasoning (spec 3.9, 3.13). The pre-filter is cheap rules only, never a model
/// call. Implemented in an outer project (e.g. RulePreFilter + AiMatchEngine); tests use fakes.
/// </summary>
public interface IMatchEngine
{
    /// <summary>Cheap rule gate: location, remote, seniority, language, blocklists, current employer.</summary>
    PreFilterResult PreFilter(SourcedPosting posting, CandidateProfileSnapshot profile);

    /// <summary>
    /// Fit-scores the posting (Sonnet-class, F1.4-BR2). A model-backed engine validates the answer with
    /// <see cref="MatchResultSchema.Contract"/> before returning it, retrying at most twice (spec 3.10). When the model is
    /// unavailable or still answers outside the schema, it throws <see cref="AIProviderException"/>; the loop records that
    /// posting as failed (Needs you) and goes on with the next.
    /// </summary>
    Task<MatchResult> ScoreAsync(SourcedPosting posting, CandidateProfileSnapshot profile, CancellationToken cancellationToken);
}

/// <param name="Passed">Whether the posting goes on to scoring.</param>
/// <param name="Reason">Why it was rejected; null when it passed.</param>
public sealed record PreFilterResult(bool Passed, string? Reason)
{
    public static PreFilterResult Pass { get; } = new(true, null);

    public static PreFilterResult Reject(string reason) => new(false, reason);
}

/// <summary>The fit of one posting (spec 3.10 <c>MatchResult { score, reasons[], gaps[], recommend }</c>).</summary>
/// <param name="Score">0-100.</param>
/// <param name="Reasons">Matched requirements and why the role fits.</param>
/// <param name="Gaps">Requirements the profile does not show.</param>
/// <param name="Recommend">Whether the model recommends applying.</param>
public sealed record MatchResult(int Score, IReadOnlyList<string> Reasons, IReadOnlyList<string> Gaps, bool Recommend);
