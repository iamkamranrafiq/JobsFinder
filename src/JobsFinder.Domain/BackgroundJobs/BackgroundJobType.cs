namespace JobsFinder.Domain.BackgroundJobs;

/// <summary>What a background job runs. Each type has its own payload.</summary>
public enum BackgroundJobType
{
    /// <summary>Runs one cycle (F0.4) and, after an interruption, resumes it from its stored stage (F1.3-BR3).</summary>
    Cycle = 0,
}
