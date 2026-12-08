using JobsFinder.Application.Cv;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tailoring;

namespace JobsFinder.Application.Applying;

/// <summary>
/// Applies through one channel and reports a precise, truthful outcome (spec 3.9, 3.12). Implemented in an outer project
/// (e.g. EmailChannel, WebFormChannel, AtsChannel:Greenhouse); tests use fakes.
/// F0.3-BR1: the port has no way to send an application yet. The sending operation and its confirmed outcome arrive with
/// F3.5, which changes the guard in FormSessionContractTests on purpose.
/// </summary>
public interface IApplicationChannel
{
    /// <summary>Stable short name stored with each application, e.g. "greenhouse".</summary>
    string Name { get; }

    /// <summary>Whether this channel can apply to the posting.</summary>
    bool CanHandle(SourcedPosting posting);

    /// <summary>
    /// Fills everything and stops before the final submit control. Never submits. A hard stop found on the way
    /// (CAPTCHA, MFA, login wall, ...) is returned as <see cref="PreparedApplication.HandOff"/>. When the channel cannot do
    /// its part (page did not load, browser crashed, mail relay down), it throws <see cref="ApplicationChannelException"/>;
    /// the loop records that one application as <see cref="ChannelOutcome.Failed"/> and goes on with the next.
    /// </summary>
    Task<PreparedApplication> PrepareAsync(ApplicationDraft draft, CancellationToken cancellationToken);
}

/// <summary>Everything a channel needs to apply to one posting.</summary>
public sealed record ApplicationDraft(Guid TenantId, SourcedPosting Posting, CandidateProfileSnapshot Profile, TailoredContent Content);

/// <param name="Draft">What was prepared.</param>
/// <param name="Channel">The channel's <see cref="IApplicationChannel.Name"/>.</param>
/// <param name="HandOff">Set when preparing hit a hard stop; the application then goes to the user.</param>
public sealed record PreparedApplication(ApplicationDraft Draft, string Channel, HandOffReason? HandOff = null);

/// <param name="Outcome">What happened.</param>
/// <param name="HandOff">Set when <paramref name="Outcome"/> is <see cref="ChannelOutcome.HandedToHuman"/>.</param>
/// <param name="FailureCode">Set when <paramref name="Outcome"/> is <see cref="ChannelOutcome.Failed"/>; never contains secrets or PII.</param>
public sealed record ChannelResult(ChannelOutcome Outcome, HandOffReason? HandOff = null, string? FailureCode = null);

/// <summary>
/// Channel outcomes (spec 3.12) that exist so far. The confirmed-send outcome is added with the sending operation (F3.5);
/// a hand-off is never upgraded to it.
/// </summary>
public enum ChannelOutcome
{
    QueuedForReview,
    HandedToHuman,
    Failed,
}

/// <summary>
/// The channel could not prepare one application. The failure code is machine-readable snake_case (e.g.
/// <c>page_unavailable</c>) and, like the message, never contains secrets, PII or page content: it is stored and logged.
/// </summary>
public sealed class ApplicationChannelException : Exception
{
    public const string DefaultFailureCode = "channel_unavailable";

    public ApplicationChannelException()
        : this(DefaultFailureCode)
    {
    }

    public ApplicationChannelException(string failureCode)
        : base($"The application channel failed: {failureCode}.") =>
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? DefaultFailureCode : failureCode;

    public ApplicationChannelException(string failureCode, Exception innerException)
        : base($"The application channel failed: {failureCode}.", innerException) =>
        FailureCode = string.IsNullOrWhiteSpace(failureCode) ? DefaultFailureCode : failureCode;

    public string FailureCode { get; } = DefaultFailureCode;
}

/// <summary>Why an application was handed to the user (spec 3.12).</summary>
public enum HandOffReason
{
    Captcha,
    Mfa,
    LoginWall,
    NativeApply,
    UnknownField,
    Unconfirmed,
    Payment,
}
