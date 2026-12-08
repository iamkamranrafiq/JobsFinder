using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Matching;
using JobsFinder.Application.Sourcing;

namespace JobsFinder.Application.Tailoring;

/// <summary>
/// Tailors the CV and writes the cover letter or outreach email and the screening answers (spec 3.9, 3.13). It reorders
/// and rephrases real profile content and never adds skills or experience. Implemented in an outer project
/// (e.g. AiContentGenerator, Opus-class per F1.4-BR2); tests use fakes. Answers are validated with
/// <see cref="TailoringSchemas"/>; when the model is unavailable or still answers outside the schema after retries,
/// <see cref="TailorAsync"/> throws <see cref="AIProviderException"/>, and the loop records that posting as failed.
/// </summary>
public interface IContentGenerator
{
    Task<TailoredContent> TailorAsync(
        SourcedPosting posting,
        CandidateProfileSnapshot profile,
        MatchResult match,
        CancellationToken cancellationToken);
}

/// <param name="Cv">The tailored CV.</param>
/// <param name="CoverLetter">Cover letter or outreach email; null when the channel needs none.</param>
/// <param name="ScreeningAnswers">Answers to the posting's screening questions.</param>
public sealed record TailoredContent(TailoredCv Cv, string? CoverLetter, IReadOnlyList<ScreeningAnswer> ScreeningAnswers);

/// <summary>The spec 3.10 <c>TailoredCv</c> schema: profile content reordered and rephrased for one posting.</summary>
public sealed record TailoredCv(string Summary, IReadOnlyList<string> Highlights, IReadOnlyList<string> Skills);

/// <summary>
/// The spec 3.10 <c>ScreeningAnswer { question, answer, sourceEvidence }</c> schema. A null answer means
/// <c>needs_human</c>: there was no evidence to answer from.
/// </summary>
public sealed record ScreeningAnswer(string Question, string? Answer, string? SourceEvidence);
