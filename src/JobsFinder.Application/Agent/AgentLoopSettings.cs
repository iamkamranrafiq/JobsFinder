namespace JobsFinder.Application.Agent;

/// <summary>Loop thresholds (D7). Per-tenant overrides come with tenant settings.</summary>
public sealed class AgentLoopSettings
{
    public const int DefaultFitThreshold = 70;

    /// <summary>Postings scoring below this are dropped.</summary>
    public int FitThreshold { get; init; } = DefaultFitThreshold;
}
