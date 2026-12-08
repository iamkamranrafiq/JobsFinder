using FluentValidation;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Entitlements;
using JobsFinder.Application.Matching;
using JobsFinder.Application.Notifications;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tailoring;
using JobsFinder.Application.Tracking;
using JobsFinder.Domain.Sourcing;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Application.Agent;

public sealed class AgentCycleRequestValidator : AbstractValidator<AgentCycleRequest>
{
    public AgentCycleRequestValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.Autonomy).IsInEnum();
    }
}

public static class AgentErrors
{
    public static readonly Error NoProfile = Error.Conflict("agent_no_profile", "Upload a CV before running the agent.");

    public static readonly Error SourceUnavailable = Error.Unavailable("agent_source_unavailable", "The job source is unavailable.");

    public static readonly Error AutonomyNotSupported = Error.Unprocessable(
        "agent_autonomy_not_supported", "Only DryRun and Review-first are supported so far.");
}

/// <summary>
/// One cycle of the agent loop (spec 3.6), in deterministic code over the provider ports only (F1.4-AC2): collect,
/// pre-filter, rank, score (within the scoring cap), drop below the fit threshold, tailor, gate, record, notify. The
/// model is used for judgment behind <see cref="IMatchEngine"/> and <see cref="IContentGenerator"/>, never for control
/// flow. A declared failure of a port for one posting is recorded as that application's Failed outcome and the cycle
/// goes on; cancellation and storage failures end it. Nothing is sent: the channel port has no sending operation yet (F0.3-BR1), and a hand-off stays a hand-off.
/// </summary>
public sealed partial class RunAgentCycleHandler(
    IValidator<AgentCycleRequest> validator,
    ICvProfileService profiles,
    IJobSource source,
    IMatchEngine matchEngine,
    IEntitlementService entitlements,
    IContentGenerator contentGenerator,
    IEnumerable<IApplicationChannel> channels,
    IApplicationTracker tracker,
    INotificationService notifications,
    AgentLoopSettings settings,
    ILogger<RunAgentCycleHandler> logger)
{
    /// <summary>Recorded when the match engine could not score a posting (spec 3.10: the item becomes Needs you).</summary>
    public const string ScoringFailureCode = "scoring_unavailable";

    /// <summary>Recorded when the content generator could not tailor for a posting.</summary>
    public const string TailoringFailureCode = "tailoring_unavailable";

    private readonly IReadOnlyList<IApplicationChannel> _channels = [.. channels];

    public async Task<Result<AgentCycleReport>> HandleAsync(AgentCycleRequest request, CancellationToken cancellationToken)
    {
        var validation = await validator.ValidateAsync(request, cancellationToken);
        if (!validation.IsValid)
        {
            return validation.ToError();
        }

        // Auto-submit needs the cancel window, whitelists and plan checks, which later features add.
        if (request.Autonomy is not (AutonomyLevel.DryRun or AutonomyLevel.ReviewFirst))
        {
            return AgentErrors.AutonomyNotSupported;
        }

        var cycleId = Guid.CreateVersion7();

        var profile = await profiles.GetActiveProfileAsync(request.TenantId, cancellationToken);
        if (profile is null)
        {
            return AgentErrors.NoProfile;
        }

        // Collect.
        JobSourceResult collected;
        try
        {
            collected = await source.FetchAsync(cancellationToken);
        }
        catch (JobSourceException e)
        {
            LogSourceUnavailable(logger, cycleId, source.Name, e.Reason);
            return AgentErrors.SourceUnavailable;
        }

        // Pre-filter (rules only), then rank: newest first, ties by id so the order is deterministic.
        var ranked = collected.Postings
            .Where(posting => matchEngine.PreFilter(posting, profile).Passed)
            .OrderByDescending(posting => posting.PostedAt ?? DateTimeOffset.MinValue)
            .ThenBy(posting => posting.ExternalId, StringComparer.Ordinal)
            .ToList();
        var rejectedByRules = collected.Postings.Count - ranked.Count;

        var applications = new List<ApplicationRecord>();
        int scored = 0, notScored = 0, belowThreshold = 0;
        foreach (var (index, posting) in ranked.Index())
        {
            // Score, within the daily scoring cap.
            var entitlement = await entitlements.TryConsumeScoringAsync(request.TenantId, cancellationToken);
            if (!entitlement.Allowed)
            {
                notScored = ranked.Count - index;
                break;
            }

            // A port that fails for one posting fails that application only (declared exceptions; cancellation and
            // storage failures still end the cycle).
            MatchResult match;
            try
            {
                match = await matchEngine.ScoreAsync(posting, profile, cancellationToken);
            }
            catch (AIProviderException) when (!cancellationToken.IsCancellationRequested)
            {
                await RecordAsync(Failed(cycleId, request.TenantId, posting, profile, null, null, ScoringFailureCode), cancellationToken);
                continue;
            }

            scored++;

            // Drop.
            if (match.Score < settings.FitThreshold)
            {
                belowThreshold++;
                continue;
            }

            // Tailor.
            TailoredContent content;
            try
            {
                content = await contentGenerator.TailorAsync(posting, profile, match, cancellationToken);
            }
            catch (AIProviderException) when (!cancellationToken.IsCancellationRequested)
            {
                await RecordAsync(Failed(cycleId, request.TenantId, posting, profile, match.Score, null, TailoringFailureCode), cancellationToken);
                continue;
            }

            // Gate, record.
            var (channel, result) = await GateAsync(request.TenantId, posting, profile, content, cancellationToken);
            await RecordAsync(
                new ApplicationRecord(
                    cycleId,
                    request.TenantId,
                    source.Name,
                    posting.ExternalId,
                    profile.ProfileId,
                    profile.Version,
                    match.Score,
                    channel,
                    result.Outcome,
                    result.HandOff,
                    result.FailureCode),
                cancellationToken);
        }

        // Notify.
        await notifications.PublishAsync(
            new AgentNotification(request.TenantId, cycleId, AgentNotificationKind.CycleCompleted, applications.Count),
            cancellationToken);

        // Hand-offs and failures both wait for the user.
        var needsYou = applications.Count(a => a.Outcome is ChannelOutcome.HandedToHuman or ChannelOutcome.Failed);
        if (needsYou > 0)
        {
            await notifications.PublishAsync(
                new AgentNotification(request.TenantId, cycleId, AgentNotificationKind.NeedsYou, needsYou),
                cancellationToken);
        }

        LogCycle(logger, cycleId, collected.Postings.Count, scored, applications.Count, needsYou);

        return new AgentCycleReport(
            cycleId, collected.Postings.Count, rejectedByRules, scored, notScored, belowThreshold, applications);

        async Task RecordAsync(ApplicationRecord record, CancellationToken ct)
        {
            if (record.Outcome == ChannelOutcome.Failed)
            {
                LogApplicationFailed(logger, cycleId, record.PostingExternalId, record.FailureCode);
            }

            await tracker.RecordAsync(record, ct);
            applications.Add(record);
        }
    }

    private ApplicationRecord Failed(
        Guid cycleId,
        Guid tenantId,
        SourcedPosting posting,
        CandidateProfileSnapshot profile,
        int? score,
        string? channel,
        string failureCode) =>
        new(cycleId, tenantId, source.Name, posting.ExternalId, profile.ProfileId, profile.Version, score, channel,
            ChannelOutcome.Failed, null, failureCode);

    /// <summary>
    /// DryRun and Review-first: prepare through the first channel that can handle the posting and stop before submit.
    /// Hard stops go to the user.
    /// </summary>
    private async Task<(string? Channel, ChannelResult Result)> GateAsync(
        Guid tenantId,
        SourcedPosting posting,
        CandidateProfileSnapshot profile,
        TailoredContent content,
        CancellationToken cancellationToken)
    {
        var channel = _channels.FirstOrDefault(c => c.CanHandle(posting));
        if (channel is null)
        {
            return (null, new ChannelResult(ChannelOutcome.HandedToHuman, HandOffReason.NativeApply));
        }

        // A question the model could not answer from evidence is a hard stop (spec 3.12).
        if (content.ScreeningAnswers.Any(TailoringSchemas.NeedsHuman))
        {
            return (channel.Name, new ChannelResult(ChannelOutcome.HandedToHuman, HandOffReason.UnknownField));
        }

        PreparedApplication prepared;
        try
        {
            prepared = await channel.PrepareAsync(new ApplicationDraft(tenantId, posting, profile, content), cancellationToken);
        }
        catch (ApplicationChannelException e) when (!cancellationToken.IsCancellationRequested)
        {
            return (channel.Name, new ChannelResult(ChannelOutcome.Failed, FailureCode: e.FailureCode));
        }

        return prepared.HandOff is { } reason
            ? (channel.Name, new ChannelResult(ChannelOutcome.HandedToHuman, reason))
            : (channel.Name, new ChannelResult(ChannelOutcome.QueuedForReview));
    }

    // Ids and counts only: everything else about a cycle is personal data or posting content.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Agent cycle {CycleId} ended: {Collected} collected, {Scored} scored, {Recorded} recorded, {NeedsYou} need the user")]
    private static partial void LogCycle(ILogger logger, Guid cycleId, int collected, int scored, int recorded, int needsYou);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent cycle {CycleId}: posting {PostingId} failed ({FailureCode})")]
    private static partial void LogApplicationFailed(ILogger logger, Guid cycleId, string postingId, string? failureCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent cycle {CycleId} stopped: source {Source} unavailable ({Reason})")]
    private static partial void LogSourceUnavailable(ILogger logger, Guid cycleId, string source, FetchFailureReason reason);
}
