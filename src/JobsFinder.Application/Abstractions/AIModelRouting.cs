namespace JobsFinder.Application.Abstractions;

/// <summary>
/// The class of model a request needs (D1). Providers map a tier to one of their configured models; until they do, they
/// use their single configured model for every tier.
/// </summary>
public enum AIModelTier
{
    /// <summary>Sonnet-class: good enough, cheaper, high volume.</summary>
    Standard,

    /// <summary>Opus-class: highest-quality writing and judgment.</summary>
    Advanced,
}

/// <summary>What a model call is for (spec 3.10, model routing).</summary>
public enum AITask
{
    ProfileExtraction,
    FitScoring,
    FormFields,
    Tailoring,
    DifficultAnswer,
}

/// <summary>F1.4-BR2 / D1: scoring and form fields use Sonnet-class models; tailoring and difficult answers Opus-class.</summary>
public static class AIModelRouting
{
    public static AIModelTier TierFor(AITask task) => task switch
    {
        AITask.ProfileExtraction or AITask.FitScoring or AITask.FormFields => AIModelTier.Standard,
        AITask.Tailoring or AITask.DifficultAnswer => AIModelTier.Advanced,
        _ => throw new ArgumentOutOfRangeException(nameof(task), task, "Unknown AI task."),
    };
}
