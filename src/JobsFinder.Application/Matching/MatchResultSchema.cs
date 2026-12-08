using FluentValidation;
using JobsFinder.Application.Abstractions;

namespace JobsFinder.Application.Matching;

/// <summary>The JSON contract of a fit-scoring answer (F1.4-BR2).</summary>
public static class MatchResultSchema
{
    public const int MaxScore = 100;
    public const int MaxItems = 20;
    public const int MaxItemLength = 500;

    public static AIJsonContract<MatchResult> Contract { get; } = new("match_result", new MatchResultValidator());
}

public sealed class MatchResultValidator : AbstractValidator<MatchResult>
{
    public MatchResultValidator()
    {
        RuleFor(x => x.Score).InclusiveBetween(0, MatchResultSchema.MaxScore);
        RuleFor(x => x.Reasons).NotNull().Must(l => l.Count <= MatchResultSchema.MaxItems);
        RuleForEach(x => x.Reasons).NotEmpty().MaximumLength(MatchResultSchema.MaxItemLength);
        RuleFor(x => x.Gaps).NotNull().Must(l => l.Count <= MatchResultSchema.MaxItems);
        RuleForEach(x => x.Gaps).NotEmpty().MaximumLength(MatchResultSchema.MaxItemLength);
    }
}
