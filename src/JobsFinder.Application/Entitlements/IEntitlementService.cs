namespace JobsFinder.Application.Entitlements;

/// <summary>
/// Enforces plan daily limits, caps and the spend ceiling in code, never in prompts (spec 3.9, 3.14). Implemented in an
/// outer project (e.g. PlanEntitlementService); tests use fakes. The check before sending an application (daily limit,
/// spend ceiling) arrives with the sending operation (F3.5, see F0.3-BR1).
/// </summary>
public interface IEntitlementService
{
    /// <summary>Uses one unit of the tenant's daily scoring cap (D7) if one is left.</summary>
    Task<EntitlementDecision> TryConsumeScoringAsync(Guid tenantId, CancellationToken cancellationToken);
}

/// <param name="Allowed">Whether the action may go ahead.</param>
/// <param name="Reason">Machine-readable reason when denied, e.g. "scoring_cap_reached".</param>
public sealed record EntitlementDecision(bool Allowed, string? Reason = null)
{
    public static EntitlementDecision Allow { get; } = new(true);

    public static EntitlementDecision Deny(string reason) => new(false, reason);
}
