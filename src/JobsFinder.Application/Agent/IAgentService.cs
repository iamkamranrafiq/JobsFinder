using JobsFinder.Application.Common;
using JobsFinder.Application.Tracking;

namespace JobsFinder.Application.Agent;

/// <summary>
/// Orchestrates one cycle of the agent loop (spec 3.6, 3.9). The port that hosts (the cycles endpoint, the worker)
/// depend on. The loop itself is <see cref="RunAgentCycleHandler"/>; the production adapter that delegates to it is
/// registered by a host with the real adapters (not yet). Tests use fakes.
/// </summary>
public interface IAgentService
{
    Task<Result<AgentCycleReport>> RunCycleAsync(AgentCycleRequest request, CancellationToken cancellationToken);
}

/// <summary>Autonomy levels (spec 3.14). The default is DryRun; the level only rises when the user raises it.</summary>
public enum AutonomyLevel
{
    /// <summary>Prepares everything and submits nothing.</summary>
    DryRun,

    /// <summary>Prepares each application and waits for one-click approval.</summary>
    ReviewFirst,

    AutoApplyScoped,
    AutoApplyBroad,
}

/// <param name="TenantId">Whose cycle it is.</param>
/// <param name="Autonomy">How far the loop may go on its own.</param>
public sealed record AgentCycleRequest(Guid TenantId, AutonomyLevel Autonomy = AutonomyLevel.DryRun);

/// <summary>What one cycle did, as counts per stage plus the applications it recorded.</summary>
/// <param name="CycleId">The cycle's id.</param>
/// <param name="Collected">Postings the source returned.</param>
/// <param name="RejectedByRules">Postings the pre-filter dropped.</param>
/// <param name="Scored">Postings the match engine scored.</param>
/// <param name="NotScored">Postings left unscored because the scoring cap was reached.</param>
/// <param name="BelowThreshold">Scored postings dropped below the fit threshold.</param>
/// <param name="Applications">Applications that reached the gate, as recorded.</param>
public sealed record AgentCycleReport(
    Guid CycleId,
    int Collected,
    int RejectedByRules,
    int Scored,
    int NotScored,
    int BelowThreshold,
    IReadOnlyList<ApplicationRecord> Applications);
