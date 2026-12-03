namespace JobsFinder.Domain.Cycles;

/// <summary>The stages of a Phase 0 cycle, in the order they run.</summary>
public enum CycleStage
{
    /// <summary>Waiting for the worker.</summary>
    Queued = 0,

    /// <summary>Checks that the posting and the active profile still exist.</summary>
    Load = 1,

    /// <summary>Fills the form in the browser (F0.3), without submitting.</summary>
    Apply = 2,

    /// <summary>Stores the outcome.</summary>
    Record = 3,
}
