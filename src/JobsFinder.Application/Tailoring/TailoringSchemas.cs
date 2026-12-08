using FluentValidation;
using JobsFinder.Application.Abstractions;

namespace JobsFinder.Application.Tailoring;

/// <summary>The JSON contracts of tailoring answers (F1.4-BR2).</summary>
public static class TailoringSchemas
{
    public const int MaxItems = 30;
    public const int ShortTextMaxLength = 500;
    public const int LongTextMaxLength = 4000;

    public static AIJsonContract<TailoredCv> TailoredCv { get; } = new("tailored_cv", new TailoredCvValidator());

    public static AIJsonContract<ScreeningAnswer> ScreeningAnswer { get; } = new("screening_answer", new ScreeningAnswerValidator());

    /// <summary>True when the answer is <c>needs_human</c>: the model had no evidence to answer from.</summary>
    public static bool NeedsHuman(ScreeningAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return string.IsNullOrWhiteSpace(answer.Answer);
    }
}

public sealed class TailoredCvValidator : AbstractValidator<TailoredCv>
{
    public TailoredCvValidator()
    {
        RuleFor(x => x.Summary).NotEmpty().MaximumLength(TailoringSchemas.LongTextMaxLength);
        RuleFor(x => x.Highlights).NotNull().Must(l => l.Count <= TailoringSchemas.MaxItems);
        RuleForEach(x => x.Highlights).NotEmpty().MaximumLength(TailoringSchemas.ShortTextMaxLength);
        RuleFor(x => x.Skills).NotNull().Must(l => l.Count <= TailoringSchemas.MaxItems);
        RuleForEach(x => x.Skills).NotEmpty().MaximumLength(TailoringSchemas.ShortTextMaxLength);
    }
}

/// <summary>Honesty rule (spec 3.10, 3.13): every answer carries the evidence it came from.</summary>
public sealed class ScreeningAnswerValidator : AbstractValidator<ScreeningAnswer>
{
    public ScreeningAnswerValidator()
    {
        RuleFor(x => x.Question).NotEmpty().MaximumLength(TailoringSchemas.ShortTextMaxLength);
        RuleFor(x => x.Answer).MaximumLength(TailoringSchemas.LongTextMaxLength);
        RuleFor(x => x.SourceEvidence)
            .NotEmpty()
            .When(x => !string.IsNullOrWhiteSpace(x.Answer))
            .WithMessage("An answer must carry its source evidence; without evidence the answer must be null (needs_human).");
        RuleFor(x => x.SourceEvidence).MaximumLength(TailoringSchemas.LongTextMaxLength);
    }
}
