using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Agent;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Notifications;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tailoring;
using JobsFinder.Domain.Sourcing;
using JobsFinder.UnitTests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Agent;

/// <summary>The whole agent loop (spec 3.6) on fake provider ports only.</summary>
[Trait("REQ", "F1.4-AC2")]
public sealed class RunAgentCycleHandlerTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Day = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly CallLog _log = new();
    private readonly FakeCvProfileService _profiles;
    private readonly FakeMatchEngine _matchEngine;
    private readonly FakeEntitlementService _entitlements;
    private readonly FakeContentGenerator _content;
    private readonly FakeApplicationChannel _channel;
    private readonly FakeApplicationTracker _tracker;
    private readonly FakeNotificationService _notifications;

    public RunAgentCycleHandlerTests()
    {
        _profiles = new FakeCvProfileService(_log);
        _matchEngine = new FakeMatchEngine(_log);
        _entitlements = new FakeEntitlementService(_log);
        _content = new FakeContentGenerator(_log);
        _channel = new FakeApplicationChannel("greenhouse", _log);
        _tracker = new FakeApplicationTracker(_log);
        _notifications = new FakeNotificationService(_log);
    }

    [Fact]
    public async Task HandleAsync_OnlyFakes_RunsWholeLoopToCompletion_F1_4_AC2()
    {
        var source = new LoggingJobSource(_log, Posting("a", Day));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(
            ["profile", "collect", "prefilter:a", "entitlement:scoring", "score:a", "tailor:a", "prepare:a", "record:a",
             "notify:CycleCompleted"],
            _log.Calls);

        var report = result.Value!;
        Assert.Equal((1, 0, 1, 0, 0), (report.Collected, report.RejectedByRules, report.Scored, report.NotScored, report.BelowThreshold));
        var record = Assert.Single(report.Applications);
        Assert.Equal(record, Assert.Single(_tracker.Records));
        Assert.Equal(
            (report.CycleId, TenantId, "fake-source", "a", _profiles.Profile!.ProfileId, 3, (int?)85, "greenhouse", ChannelOutcome.QueuedForReview, (HandOffReason?)null, (string?)null),
            (record.CycleId, record.TenantId, record.Source, record.PostingExternalId, record.ProfileId, record.ProfileVersion, record.MatchScore, record.Channel, record.Outcome, record.HandOff, record.FailureCode));
        Assert.Equal(
            new AgentNotification(TenantId, report.CycleId, AgentNotificationKind.CycleCompleted, 1),
            Assert.Single(_notifications.Notifications));
    }

    [Fact]
    public async Task HandleAsync_RanksNewestFirstThenById_F1_4_AC2()
    {
        var source = new LoggingJobSource(_log, Posting("old", Day.AddDays(-2)), Posting("b", Day), Posting("a", Day), Posting("undated", null));

        await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.Equal(["a", "b", "old", "undated"], _matchEngine.Scored.Select(p => p.ExternalId));
    }

    [Fact]
    public async Task HandleAsync_ScoreBelowThreshold_DropsPosting_F1_4_AC2()
    {
        _matchEngine.ScoreFor = p => p.ExternalId == "low" ? AgentLoopSettings.DefaultFitThreshold - 1 : AgentLoopSettings.DefaultFitThreshold;
        var source = new LoggingJobSource(_log, Posting("low", Day), Posting("ok", Day.AddHours(-1)));

        var report = (await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None)).Value!;

        Assert.Equal((2, 1), (report.Scored, report.BelowThreshold));
        Assert.Equal("ok", Assert.Single(_tracker.Records).PostingExternalId);
        Assert.DoesNotContain("tailor:low", _log.Calls);
    }

    [Fact]
    public async Task HandleAsync_PreFilterRejects_DoesNotScore_F1_4_AC2()
    {
        _matchEngine.Passes = p => p.ExternalId != "blocked";
        var source = new LoggingJobSource(_log, Posting("blocked", Day), Posting("ok", Day));

        var report = (await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None)).Value!;

        Assert.Equal((2, 1, 1), (report.Collected, report.RejectedByRules, report.Scored));
        Assert.Equal("ok", Assert.Single(_matchEngine.Scored).ExternalId);
    }

    [Fact]
    public async Task HandleAsync_ScoringCapReached_StopsScoring_F1_4_AC2()
    {
        _entitlements.ScoringCap = 1;
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day.AddHours(-1)), Posting("c", Day.AddHours(-2)));

        var report = (await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None)).Value!;

        Assert.Equal((1, 2), (report.Scored, report.NotScored));
        Assert.Equal("a", Assert.Single(_matchEngine.Scored).ExternalId);
    }

    [Theory]
    [InlineData(AutonomyLevel.DryRun)]
    [InlineData(AutonomyLevel.ReviewFirst)]
    public async Task HandleAsync_DryRunOrReviewFirst_PreparesAndQueuesForReview_F1_4_AC2(AutonomyLevel autonomy)
    {
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day));

        var report = (await Handler(source).HandleAsync(new AgentCycleRequest(TenantId, autonomy), CancellationToken.None)).Value!;

        Assert.Equal(["a", "b"], _channel.Prepared.Select(d => d.Posting.ExternalId));
        Assert.All(report.Applications, a => Assert.Equal(ChannelOutcome.QueuedForReview, a.Outcome));
    }

    [Fact]
    public async Task HandleAsync_ChannelHandsOff_RecordsHandOffAndNotifiesNeedsYou_F1_4_AC2()
    {
        _channel.HandOff = HandOffReason.Captcha;
        var source = new LoggingJobSource(_log, Posting("a", Day));

        var report = (await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None)).Value!;

        var record = Assert.Single(_tracker.Records);
        Assert.Equal((ChannelOutcome.HandedToHuman, (HandOffReason?)HandOffReason.Captcha), (record.Outcome, record.HandOff));
        Assert.Equal(
            [AgentNotificationKind.CycleCompleted, AgentNotificationKind.NeedsYou],
            _notifications.Notifications.Select(n => n.Kind));
        Assert.Equal(1, _notifications.Notifications[1].Count);
        Assert.Equal(report.CycleId, _notifications.Notifications[1].CycleId);
    }

    [Fact]
    public async Task HandleAsync_UnansweredScreeningQuestion_HandsOffWithoutPreparing_F1_4_AC2()
    {
        _content.Answers = [new ScreeningAnswer("Why us?", null, null)];
        var source = new LoggingJobSource(_log, Posting("a", Day));

        await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        var record = Assert.Single(_tracker.Records);
        Assert.Equal((ChannelOutcome.HandedToHuman, (HandOffReason?)HandOffReason.UnknownField), (record.Outcome, record.HandOff));
        Assert.Empty(_channel.Prepared);
    }

    [Fact]
    public async Task HandleAsync_NoChannelCanHandle_HandsOff_F1_4_AC2()
    {
        _channel.Handles = _ => false;
        var source = new LoggingJobSource(_log, Posting("a", Day));

        await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        var record = Assert.Single(_tracker.Records);
        Assert.Equal((null, ChannelOutcome.HandedToHuman, (HandOffReason?)HandOffReason.NativeApply), (record.Channel, record.Outcome, record.HandOff));
    }

    [Fact]
    public async Task HandleAsync_ChannelFails_RecordsFailedAndContinues_F1_4_AC2()
    {
        _channel.FailsWith = p => p.ExternalId == "a" ? new ApplicationChannelException("page_unavailable") : null;
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day.AddHours(-1)));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(
            [("a", "greenhouse", ChannelOutcome.Failed, "page_unavailable"), ("b", "greenhouse", ChannelOutcome.QueuedForReview, null)],
            _tracker.Records.Select(r => (r.PostingExternalId, r.Channel, r.Outcome, r.FailureCode)));
        Assert.Equal(_tracker.Records, result.Value!.Applications);
        AssertNotified(result.Value.CycleId, recorded: 2, needsYou: 1);
    }

    [Fact]
    public async Task HandleAsync_ScoringFails_RecordsFailedAndContinues_F1_4_AC2()
    {
        _matchEngine.FailsWith = p => p.ExternalId == "a" ? new AIProviderException("model unavailable") : null;
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day.AddHours(-1)));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, result.Value!.Scored);
        Assert.Equal(
            [("a", (int?)null, (string?)null, ChannelOutcome.Failed, RunAgentCycleHandler.ScoringFailureCode),
             ("b", 85, "greenhouse", ChannelOutcome.QueuedForReview, null)],
            _tracker.Records.Select(r => (r.PostingExternalId, r.MatchScore, r.Channel, r.Outcome, r.FailureCode)));
        Assert.DoesNotContain("tailor:a", _log.Calls);
        AssertNotified(result.Value.CycleId, recorded: 2, needsYou: 1);
    }

    [Fact]
    public async Task HandleAsync_TailoringFails_RecordsFailedAndContinues_F1_4_AC2()
    {
        _content.FailsWith = p => p.ExternalId == "a" ? new AIProviderException("model unavailable") : null;
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day.AddHours(-1)));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(
            [("a", (int?)85, ChannelOutcome.Failed, RunAgentCycleHandler.TailoringFailureCode), ("b", 85, ChannelOutcome.QueuedForReview, null)],
            _tracker.Records.Select(r => (r.PostingExternalId, r.MatchScore, r.Outcome, r.FailureCode)));
        Assert.DoesNotContain("prepare:a", _log.Calls);
        AssertNotified(result.Value!.CycleId, recorded: 2, needsYou: 1);
    }

    [Fact]
    public async Task HandleAsync_CancelledInChannel_Propagates_F1_4_AC2()
    {
        using var cts = new CancellationTokenSource();
        _channel.FailsWith = _ =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        };
        var source = new LoggingJobSource(_log, Posting("a", Day), Posting("b", Day.AddHours(-1)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Handler(source).HandleAsync(new AgentCycleRequest(TenantId), cts.Token));

        Assert.Empty(_tracker.Records);
        Assert.DoesNotContain("score:b", _log.Calls);
    }

    [Fact]
    public async Task HandleAsync_NoProfile_EndsWithError_F1_4_AC2()
    {
        _profiles.Profile = null;
        var source = new LoggingJobSource(_log, Posting("a", Day));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.Equal(AgentErrors.NoProfile, result.Error);
        Assert.Equal(["profile"], _log.Calls);
    }

    [Fact]
    public async Task HandleAsync_SourceUnavailable_EndsWithError_F1_4_AC2()
    {
        var source = new LoggingJobSource(_log) { Error = new JobSourceException(FetchFailureReason.Unreachable, "down") };

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), CancellationToken.None);

        Assert.Equal(AgentErrors.SourceUnavailable, result.Error);
        Assert.Empty(_tracker.Records);
        Assert.Empty(_notifications.Notifications);
    }

    [Theory]
    [InlineData(AutonomyLevel.AutoApplyScoped)]
    [InlineData(AutonomyLevel.AutoApplyBroad)]
    public async Task HandleAsync_AutoApplyLevel_NotSupportedYet_F1_4_AC2(AutonomyLevel autonomy)
    {
        var source = new LoggingJobSource(_log, Posting("a", Day));

        var result = await Handler(source).HandleAsync(new AgentCycleRequest(TenantId, autonomy), CancellationToken.None);

        Assert.Equal(AgentErrors.AutonomyNotSupported, result.Error);
        Assert.Empty(_log.Calls);
    }

    [Fact]
    public async Task HandleAsync_EmptyTenant_ReturnsValidationError_F1_4_AC2()
    {
        var result = await Handler(new LoggingJobSource(_log)).HandleAsync(new AgentCycleRequest(Guid.Empty), CancellationToken.None);

        Assert.Equal("validation_failed", result.Error?.Code);
        Assert.Empty(_log.Calls);
    }

    [Fact]
    public async Task HandleAsync_PassesCancellationTokenToEveryPort_F1_4_AC2()
    {
        using var cts = new CancellationTokenSource();
        var source = new LoggingJobSource(_log, Posting("a", Day));
        _channel.HandOff = HandOffReason.Mfa;

        await Handler(source).HandleAsync(new AgentCycleRequest(TenantId), cts.Token);

        Assert.Equal(_log.Calls.Count(c => !c.StartsWith("prefilter:", StringComparison.Ordinal)), _log.Tokens.Count);
        Assert.All(_log.Tokens, token => Assert.Equal(cts.Token, token));
    }

    private void AssertNotified(Guid cycleId, int recorded, int needsYou) =>
        Assert.Equal(
            [new AgentNotification(TenantId, cycleId, AgentNotificationKind.CycleCompleted, recorded),
             new AgentNotification(TenantId, cycleId, AgentNotificationKind.NeedsYou, needsYou)],
            _notifications.Notifications);

    private RunAgentCycleHandler Handler(IJobSource source) => new(
        new AgentCycleRequestValidator(),
        _profiles,
        source,
        _matchEngine,
        _entitlements,
        _content,
        [_channel],
        _tracker,
        _notifications,
        new AgentLoopSettings(),
        NullLogger<RunAgentCycleHandler>.Instance);

    internal static SourcedPosting Posting(string id, DateTimeOffset? postedAt) =>
        new(id, "Acme", "Engineer", "Remote", true, "Build things.", $"https://job-boards.greenhouse.io/acme/jobs/{id}", postedAt);
}
