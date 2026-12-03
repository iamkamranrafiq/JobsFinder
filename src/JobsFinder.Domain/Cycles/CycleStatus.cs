namespace JobsFinder.Domain.Cycles;

/// <summary>
/// Where a cycle is. The last three are its outcome (F0.4-BR2); there is no submitted state in Phase 0.
/// </summary>
public enum CycleStatus
{
    /// <summary>Waiting for the worker.</summary>
    Queued = 0,

    Running = 1,

    /// <summary>The form is filled up to, and not including, its submit control.</summary>
    Prepared = 2,

    /// <summary>The candidate has to continue; the reason says why.</summary>
    NeedsYou = 3,

    Failed = 4,
}
