using System.Text.Json.Nodes;
using FluentValidation;
using JobsFinder.Application;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Agent;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.IntegrationTests.QA.JF33;

/// <summary>Independent QA of JF-33: the agent loop on in-test fakes, model routing and JSON contracts.</summary>
[Trait("Category", "QA")]
public sealed class AgentLoopQaTests
{
    // ---------- local fakes (QA's own, independent of the developer's) ----------

    private sealed class World
    {
        public Guid Tenant { get; set; } = Guid.NewGuid();
        public CandidateProfileSnapshot? Profile { get; set; } = new(Guid.NewGuid(), 3, CandidateProfileDataDto.Empty);
        public List<SourcedPosting> Postings { get; set; } = [];
        public Func<SourcedPosting, int> ScoreOf { get; set; } = _ => 90;
        public Func<SourcedPosting, bool> PreFilterPass { get; set; } = _ => true;
        public Func<SourcedPosting, Exception?> ScoreThrows { get; set; } = _ => null;
        public Func<SourcedPosting, Exception?> TailorThrows { get; set; } = _ => null;
        public Func<SourcedPosting, Exception?> PrepareThrows { get; set; } = _ => null;
        public Func<SourcedPosting, HandOffReason?> PrepareHandOff { get; set; } = _ => null;
        public Func<bool> ScoringAllowed { get; set; } = () => true;
        public int ScoringCap { get; set; } = int.MaxValue;
        public Exception? SourceThrows { get; set; }
        public Exception? TrackerThrows { get; set; }
        public IReadOnlyList<ScreeningAnswer> Answers { get; set; } = [];
        public bool ChannelHandles { get; set; } = true;
        public bool SecondChannel { get; set; }

        public List<string> ScoredOrder { get; set; } = [];
        public List<ApplicationRecord> Recorded { get; set; } = [];
        public List<AgentNotification> Notes { get; set; } = [];
        public List<Guid> TenantsSeen { get; set; } = [];
        public List<ApplicationDraft> Drafts { get; set; } = [];
        public int FetchCalls { get; set; }
        public int PrepareCalls { get; set; }
        public int ProfileCalls { get; set; }
        public int Consumed { get; set; }
        public List<string> ChannelsUsed { get; set; } = [];

        public RunAgentCycleHandler Build(int threshold = 70)
        {
            var channels = new List<IApplicationChannel> { new Channel(this, "first") };
            if (SecondChannel) channels.Add(new Channel(this, "second"));
            return new RunAgentCycleHandler(
                new AgentCycleRequestValidator(),
                new Profiles(this),
                new Source(this),
                new Engine(this),
                new Entitle(this),
                new Generator(this),
                channels,
                new Tracker(this),
                new Notifier(this),
                new AgentLoopSettings { FitThreshold = threshold },
                NullLogger<RunAgentCycleHandler>.Instance);
        }
    }

    private sealed class Profiles(World w) : ICvProfileService
    {
        public Task<CandidateProfileSnapshot?> GetActiveProfileAsync(Guid tenantId, CancellationToken ct)
        {
            w.ProfileCalls++;
            w.TenantsSeen.Add(tenantId);
            return Task.FromResult(w.Profile);
        }
    }

    private sealed class Source(World w) : IJobSource
    {
        public string Name => "qa-source";

        public Task<JobSourceResult> FetchAsync(CancellationToken ct)
        {
            w.FetchCalls++;
            if (w.SourceThrows is not null) throw w.SourceThrows;
            return Task.FromResult(new JobSourceResult(w.Postings, 0));
        }
    }

    private sealed class Engine(World w) : IMatchEngine
    {
        public PreFilterResult PreFilter(SourcedPosting posting, CandidateProfileSnapshot profile) =>
            w.PreFilterPass(posting) ? PreFilterResult.Pass : PreFilterResult.Reject("rule");

        public Task<MatchResult> ScoreAsync(SourcedPosting posting, CandidateProfileSnapshot profile, CancellationToken ct)
        {
            w.ScoredOrder.Add(posting.ExternalId);
            if (w.ScoreThrows(posting) is { } e) throw e;
            return Task.FromResult(new MatchResult(w.ScoreOf(posting), ["r"], [], true));
        }
    }

    private sealed class Entitle(World w) : IEntitlementService
    {
        public Task<EntitlementDecision> TryConsumeScoringAsync(Guid tenantId, CancellationToken ct)
        {
            w.TenantsSeen.Add(tenantId);
            if (w.Consumed >= w.ScoringCap || !w.ScoringAllowed()) return Task.FromResult(EntitlementDecision.Deny("scoring_cap_reached"));
            w.Consumed++;
            return Task.FromResult(EntitlementDecision.Allow);
        }
    }

    private sealed class Generator(World w) : IContentGenerator
    {
        public Task<TailoredContent> TailorAsync(SourcedPosting posting, CandidateProfileSnapshot profile, MatchResult match, CancellationToken ct)
        {
            if (w.TailorThrows(posting) is { } e) throw e;
            return Task.FromResult(new TailoredContent(new TailoredCv("s", ["h"], ["k"]), "cover", w.Answers));
        }
    }

    private sealed class Channel(World w, string name) : IApplicationChannel
    {
        public string Name => name;

        public bool CanHandle(SourcedPosting posting) => w.ChannelHandles;

        public Task<PreparedApplication> PrepareAsync(ApplicationDraft draft, CancellationToken ct)
        {
            w.PrepareCalls++;
            w.ChannelsUsed.Add(name);
            w.Drafts.Add(draft);
            if (w.PrepareThrows(draft.Posting) is { } e) throw e;
            return Task.FromResult(new PreparedApplication(draft, name, w.PrepareHandOff(draft.Posting)));
        }
    }

    private sealed class Tracker(World w) : IApplicationTracker
    {
        public Task RecordAsync(ApplicationRecord record, CancellationToken ct)
        {
            if (w.TrackerThrows is not null) throw w.TrackerThrows;
            w.Recorded.Add(record);
            return Task.CompletedTask;
        }
    }

    private sealed class Notifier(World w) : INotificationService
    {
        public Task PublishAsync(AgentNotification n, CancellationToken ct)
        {
            w.Notes.Add(n);
            return Task.CompletedTask;
        }
    }

    private static SourcedPosting P(string id, DateTimeOffset? posted = null) =>
        new(id, "Acme", "Dev " + id, "Remote", true, "desc", "https://example.test/" + id, posted);

    private static World WorldWith(int n)
    {
        var w = new World();
        for (var i = 0; i < n; i++) w.Postings.Add(P($"p{i}", DateTimeOffset.UtcNow.AddDays(-i)));
        return w;
    }

    private static Task<Result<AgentCycleReport>> Run(World w, AutonomyLevel a = AutonomyLevel.DryRun, int threshold = 70, CancellationToken ct = default) =>
        w.Build(threshold).HandleAsync(new AgentCycleRequest(w.Tenant, a), ct);

    // ---------- loop ----------

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC01_AllFakes_DryRun_CompletesAndRecordsEveryApplication()
    {
        var w = WorldWith(3);
        var r = await Run(w);
        Assert.True(r.IsSuccess);
        var rep = r.Value!;
        Assert.Equal(3, rep.Collected);
        Assert.Equal(3, rep.Scored);
        Assert.Equal(3, rep.Applications.Count);
        Assert.Equal(3, w.Recorded.Count);
        Assert.All(rep.Applications, a => Assert.Equal(ChannelOutcome.QueuedForReview, a.Outcome));
        Assert.All(rep.Applications, a => Assert.Equal("first", a.Channel));
        Assert.Contains(w.Notes, n => n.Kind == AgentNotificationKind.CycleCompleted && n.Count == 3);
        Assert.DoesNotContain(w.Notes, n => n.Kind == AgentNotificationKind.NeedsYou);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC02_ReviewFirst_CompletesWithoutSubmitting()
    {
        var w = WorldWith(2);
        var r = await Run(w, AutonomyLevel.ReviewFirst);
        Assert.True(r.IsSuccess);
        Assert.All(r.Value!.Applications, a => Assert.Equal(ChannelOutcome.QueuedForReview, a.Outcome));
        Assert.Equal(Enum.GetNames<ChannelOutcome>().OrderBy(x => x), ["Failed", "HandedToHuman", "QueuedForReview"]);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC03_EmptySource_SucceedsWithZeroCounts()
    {
        var w = WorldWith(0);
        var r = await Run(w);
        Assert.True(r.IsSuccess);
        Assert.Equal(0, r.Value!.Collected);
        Assert.Empty(r.Value.Applications);
        Assert.Single(w.Notes);
        Assert.Equal(AgentNotificationKind.CycleCompleted, w.Notes[0].Kind);
        Assert.Equal(0, w.Notes[0].Count);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC04_FitThreshold_BoundaryIs70Inclusive()
    {
        var w = WorldWith(3);
        w.ScoreOf = p => p.ExternalId switch { "p0" => 69, "p1" => 70, _ => 71 };
        var r = await Run(w);
        Assert.Equal(1, r.Value!.BelowThreshold);
        Assert.Equal(3, r.Value.Scored);
        Assert.Equal(2, r.Value.Applications.Count);
        Assert.DoesNotContain(r.Value.Applications, a => a.PostingExternalId == "p0");
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC05_PreFilterRejects_AreCountedAndNeverScored()
    {
        var w = WorldWith(4);
        w.PreFilterPass = p => p.ExternalId is "p0" or "p3";
        var r = await Run(w);
        Assert.Equal(2, r.Value!.RejectedByRules);
        Assert.Equal(2, r.Value.Scored);
        Assert.DoesNotContain("p1", w.ScoredOrder);
        Assert.DoesNotContain("p2", w.ScoredOrder);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC06_ScoringCap_LeavesRestNotScored()
    {
        var w = WorldWith(4);
        w.ScoringCap = 2;
        var r = await Run(w);
        Assert.Equal(2, r.Value!.Scored);
        Assert.Equal(2, r.Value.NotScored);
        Assert.Equal(2, r.Value.Applications.Count);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC06b_ScoringCapZero_ScoresNothing()
    {
        var w = WorldWith(3);
        w.ScoringCap = 0;
        var r = await Run(w);
        Assert.True(r.IsSuccess);
        Assert.Equal(0, r.Value!.Scored);
        Assert.Equal(3, r.Value.NotScored);
        Assert.Empty(w.ScoredOrder);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC07_Ranking_NewestFirst_TiesByIdOrdinal_NullDateLast()
    {
        var w = new World();
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        w.Postings = [P("b", t), P("none"), P("a", t), P("new", t.AddDays(5)), P("B", t)];
        await Run(w);
        Assert.Equal(["new", "B", "a", "b", "none"], w.ScoredOrder);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC08_EmptyTenant_ReturnsValidationError()
    {
        var w = WorldWith(1);
        var r = await w.Build().HandleAsync(new AgentCycleRequest(Guid.Empty), default);
        Assert.False(r.IsSuccess);
        Assert.Equal(ErrorType.Validation, r.Error!.Type);
        Assert.Equal(0, w.FetchCalls);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC09_UndefinedAutonomy_ReturnsValidationError()
    {
        var w = WorldWith(1);
        var r = await w.Build().HandleAsync(new AgentCycleRequest(w.Tenant, (AutonomyLevel)99), default);
        Assert.Equal(ErrorType.Validation, r.Error!.Type);
        Assert.Equal(0, w.FetchCalls);
    }

    [Theory, Trait("REQ", "F1.4-AC2")]
    [InlineData(AutonomyLevel.AutoApplyScoped)]
    [InlineData(AutonomyLevel.AutoApplyBroad)]
    public async Task TC10_AutoApplyLevels_AreUnprocessable_AndTouchNothing(AutonomyLevel level)
    {
        var w = WorldWith(2);
        var r = await Run(w, level);
        Assert.Equal(ErrorType.Unprocessable, r.Error!.Type);
        Assert.Equal("agent_autonomy_not_supported", r.Error.Code);
        Assert.Equal(0, w.FetchCalls);
        Assert.Equal(0, w.ProfileCalls);
        Assert.Empty(w.Recorded);
        Assert.Empty(w.Notes);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC11_NoProfile_ReturnsConflict_WithoutFetching()
    {
        var w = WorldWith(2);
        w.Profile = null;
        var r = await Run(w);
        Assert.Equal(ErrorType.Conflict, r.Error!.Type);
        Assert.Equal("agent_no_profile", r.Error.Code);
        Assert.Equal(0, w.FetchCalls);
        Assert.Empty(w.Notes);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC12_SourceUnavailable_ReturnsUnavailable_NothingRecorded()
    {
        var w = WorldWith(2);
        w.SourceThrows = new JobSourceException(FetchFailureReason.Unreachable, "down");
        var r = await Run(w);
        Assert.Equal(ErrorType.Unavailable, r.Error!.Type);
        Assert.Equal("agent_source_unavailable", r.Error.Code);
        Assert.Empty(w.Recorded);
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public async Task TC13_ScoringFailure_RecordsFailed_AndContinues()
    {
        var w = WorldWith(3);
        w.ScoreThrows = p => p.ExternalId == "p1" ? new AIProviderException("down") : null;
        var r = await Run(w);
        Assert.True(r.IsSuccess);
        Assert.Equal(3, r.Value!.Applications.Count);
        var failed = Assert.Single(r.Value.Applications, a => a.Outcome == ChannelOutcome.Failed);
        Assert.Equal("p1", failed.PostingExternalId);
        Assert.Equal(RunAgentCycleHandler.ScoringFailureCode, failed.FailureCode);
        Assert.Null(failed.MatchScore);
        Assert.Equal(2, r.Value.Scored);
        Assert.Contains(w.Notes, n => n.Kind == AgentNotificationKind.NeedsYou && n.Count == 1);
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public async Task TC14_TailoringFailure_RecordsFailed_KeepsScore()
    {
        var w = WorldWith(2);
        w.TailorThrows = p => p.ExternalId == "p0" ? new AIProviderException("schema") : null;
        var r = await Run(w);
        var failed = Assert.Single(r.Value!.Applications, a => a.Outcome == ChannelOutcome.Failed);
        Assert.Equal(RunAgentCycleHandler.TailoringFailureCode, failed.FailureCode);
        Assert.Equal(90, failed.MatchScore);
        Assert.Equal(1, w.PrepareCalls);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC15_ChannelFailure_RecordsCode_AndContinues()
    {
        var w = WorldWith(2);
        w.PrepareThrows = p => p.ExternalId == "p0" ? new ApplicationChannelException("page_unavailable") : null;
        var r = await Run(w);
        var failed = Assert.Single(r.Value!.Applications, a => a.Outcome == ChannelOutcome.Failed);
        Assert.Equal("page_unavailable", failed.FailureCode);
        Assert.Equal("first", failed.Channel);
        Assert.Single(r.Value.Applications, a => a.Outcome == ChannelOutcome.QueuedForReview);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC15b_ChannelFailure_BlankCode_FallsBackToDefault()
    {
        Assert.Equal(ApplicationChannelException.DefaultFailureCode, new ApplicationChannelException("  ").FailureCode);
        var w = WorldWith(1);
        w.PrepareThrows = _ => new ApplicationChannelException("");
        var r = await Run(w);
        Assert.Equal("channel_unavailable", r.Value!.Applications.Single().FailureCode);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC16_Cancellation_EndsCycle_NotRecordedAsFailed()
    {
        var w = WorldWith(2);
        using var cts = new CancellationTokenSource();
        w.ScoreThrows = _ =>
        {
            cts.Cancel();
            return new AIProviderException("cancelled mid-call");
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Run(w, ct: cts.Token));
        Assert.Empty(w.Recorded);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC17_TrackerFailure_EndsCycle()
    {
        var w = WorldWith(2);
        w.TrackerThrows = new InvalidOperationException("db down");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(w));
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC18_NoChannel_HandsToHuman_NativeApply()
    {
        var w = WorldWith(1);
        w.ChannelHandles = false;
        var r = await Run(w);
        var a = r.Value!.Applications.Single();
        Assert.Equal(ChannelOutcome.HandedToHuman, a.Outcome);
        Assert.Equal(HandOffReason.NativeApply, a.HandOff);
        Assert.Null(a.Channel);
        Assert.Equal(0, w.PrepareCalls);
        Assert.Contains(w.Notes, n => n.Kind == AgentNotificationKind.NeedsYou && n.Count == 1);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC19_UnansweredScreeningQuestion_HandsToHuman_WithoutPreparing()
    {
        var w = WorldWith(1);
        w.Answers = [new ScreeningAnswer("Visa?", null, null)];
        var r = await Run(w);
        var a = r.Value!.Applications.Single();
        Assert.Equal(HandOffReason.UnknownField, a.HandOff);
        Assert.Equal(ChannelOutcome.HandedToHuman, a.Outcome);
        Assert.Equal(0, w.PrepareCalls);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC19b_WhitespaceAnswer_CountsAsNeedsHuman()
    {
        var w = WorldWith(1);
        w.Answers = [new ScreeningAnswer("Q", "   ", null)];
        var r = await Run(w);
        Assert.Equal(HandOffReason.UnknownField, r.Value!.Applications.Single().HandOff);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC20_ChannelHardStop_IsHandedToHuman_NeverUpgraded()
    {
        var w = WorldWith(1);
        w.PrepareHandOff = _ => HandOffReason.Captcha;
        var r = await Run(w);
        var a = r.Value!.Applications.Single();
        Assert.Equal(ChannelOutcome.HandedToHuman, a.Outcome);
        Assert.Equal(HandOffReason.Captcha, a.HandOff);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC21_FirstCapableChannel_Wins()
    {
        var w = WorldWith(2);
        w.SecondChannel = true;
        await Run(w);
        Assert.All(w.ChannelsUsed, c => Assert.Equal("first", c));
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC22_TenantId_FlowsToEveryPortAndRecord()
    {
        var w = WorldWith(2);
        await Run(w);
        Assert.NotEmpty(w.TenantsSeen);
        Assert.All(w.TenantsSeen, t => Assert.Equal(w.Tenant, t));
        Assert.All(w.Recorded, a => Assert.Equal(w.Tenant, a.TenantId));
        Assert.All(w.Drafts, d => Assert.Equal(w.Tenant, d.TenantId));
        Assert.All(w.Notes, n => Assert.Equal(w.Tenant, n.TenantId));
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC23_RecordCarriesProfileVersion_Source_AndCycleId()
    {
        var w = WorldWith(1);
        var r = await Run(w);
        var a = r.Value!.Applications.Single();
        Assert.Equal(w.Profile!.ProfileId, a.ProfileId);
        Assert.Equal(3, a.ProfileVersion);
        Assert.Equal("qa-source", a.Source);
        Assert.Equal(r.Value.CycleId, a.CycleId);
        Assert.NotEqual(Guid.Empty, r.Value.CycleId);
        Assert.All(w.Notes, n => Assert.Equal(r.Value.CycleId, n.CycleId));
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC23b_TwoCycles_GetDistinctIds()
    {
        var w = WorldWith(1);
        var a = await Run(w);
        var b = await Run(w);
        Assert.NotEqual(a.Value!.CycleId, b.Value!.CycleId);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC33_ThresholdOverride_IsHonoured()
    {
        var w = WorldWith(2);
        w.ScoreOf = p => p.ExternalId == "p0" ? 85 : 95;
        var r = await Run(w, threshold: 90);
        Assert.Equal(1, r.Value!.BelowThreshold);
        Assert.Single(r.Value.Applications);
        Assert.Equal(70, AgentLoopSettings.DefaultFitThreshold);
        Assert.Equal(70, new AgentLoopSettings().FitThreshold);
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public async Task TC34_MixedCycle_ReportCountsAreConsistent()
    {
        var w = WorldWith(6);
        w.PreFilterPass = p => p.ExternalId != "p5";
        w.ScoringCap = 4;
        w.ScoreOf = p => p.ExternalId == "p1" ? 10 : 80;
        w.ScoreThrows = p => p.ExternalId == "p2" ? new AIProviderException("x") : null;
        var r = (await Run(w)).Value!;
        Assert.Equal(6, r.Collected);
        Assert.Equal(1, r.RejectedByRules);
        // 5 passed pre-filter; 4 consumed cap, 1 not scored; p2 failed scoring (not counted as scored)
        Assert.Equal(1, r.NotScored);
        Assert.Equal(3, r.Scored);
        Assert.Equal(1, r.BelowThreshold);
        Assert.Equal(r.Applications.Count, w.Recorded.Count);
    }

    // ---------- DI / config swap (BR3) ----------

    private static ServiceProvider Container(World w, Action<IServiceCollection>? tweak = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddApplication();
        s.AddAgentLoop();
        s.AddSingleton<ICvProfileService>(new Profiles(w));
        s.AddSingleton<IJobSource>(new Source(w));
        s.AddSingleton<IMatchEngine>(new Engine(w));
        s.AddSingleton<IEntitlementService>(new Entitle(w));
        s.AddSingleton<IContentGenerator>(new Generator(w));
        s.AddSingleton<IApplicationChannel>(new Channel(w, "di-channel"));
        s.AddSingleton<IApplicationTracker>(new Tracker(w));
        s.AddSingleton<INotificationService>(new Notifier(w));
        tweak?.Invoke(s);
        return s.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = false });
    }

    [Fact, Trait("REQ", "F1.4-BR3")]
    public async Task TC24_DiOnly_ResolvesHandler_AndSwappingAdapterChangesBehaviour()
    {
        var w = WorldWith(2);
        using (var sp = Container(w))
        using (var scope = sp.CreateScope())
        {
            var h = scope.ServiceProvider.GetRequiredService<RunAgentCycleHandler>();
            var r = await h.HandleAsync(new AgentCycleRequest(w.Tenant), default);
            Assert.True(r.IsSuccess);
            Assert.All(r.Value!.Applications, a => Assert.Equal("di-channel", a.Channel));
        }

        // Swap only the source registration (DI change, no code change in the loop).
        var w2 = WorldWith(1);
        var alt = new World { Tenant = w.Tenant, Postings = [P("x1"), P("x2"), P("x3")] };
        using var sp2 = Container(w2, s => s.AddSingleton<IJobSource>(new Source(alt)));
        using var scope2 = sp2.CreateScope();
        var r2 = await scope2.ServiceProvider.GetRequiredService<RunAgentCycleHandler>()
            .HandleAsync(new AgentCycleRequest(w.Tenant), default);
        Assert.Equal(3, r2.Value!.Collected);
        Assert.Equal(1, alt.FetchCalls);
        Assert.Equal(0, w2.FetchCalls);
    }

    [Fact, Trait("REQ", "F1.4-BR3")]
    public void TC25_AgentLoopWithoutAdapters_FailsToResolve()
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddApplication();
        s.AddAgentLoop();
        using var sp = s.BuildServiceProvider();
        using var scope = sp.CreateScope();
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<RunAgentCycleHandler>());
    }

    // ---------- model routing / contracts (BR2) ----------

    [Theory, Trait("REQ", "F1.4-BR2")]
    [InlineData(AITask.ProfileExtraction, AIModelTier.Standard)]
    [InlineData(AITask.FitScoring, AIModelTier.Standard)]
    [InlineData(AITask.FormFields, AIModelTier.Standard)]
    [InlineData(AITask.Tailoring, AIModelTier.Advanced)]
    [InlineData(AITask.DifficultAnswer, AIModelTier.Advanced)]
    public void TC26_ModelRouting_FollowsD1(AITask task, AIModelTier tier) =>
        Assert.Equal(tier, AIModelRouting.TierFor(task));

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC26b_ModelRouting_CoversEveryTask_AndRejectsUnknown()
    {
        foreach (var t in Enum.GetValues<AITask>()) _ = AIModelRouting.TierFor(t);
        Assert.Throws<ArgumentOutOfRangeException>(() => AIModelRouting.TierFor((AITask)999));
        Assert.Equal(AIModelTier.Standard, new AIJsonRequest("s", "u", "{}", "n").Tier);
    }

    private const string ValidMatch = """{"score":80,"reasons":["fits"],"gaps":[],"recommend":true}""";

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC27_MatchContract_AcceptsValidAnswer()
    {
        var p = MatchResultSchema.Contract.Parse(ValidMatch);
        Assert.True(p.IsValid);
        Assert.Equal(80, p.Value!.Score);
        Assert.Empty(p.Errors);
    }

    [Theory, Trait("REQ", "F1.4-BR2")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"score":80,"reasons":["a"],"gaps":[]}""")]
    [InlineData("""{"score":80,"reasons":["a"],"gaps":[],"recommend":true,"extra":1}""")]
    [InlineData("""{"score":"80","reasons":["a"],"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":101,"reasons":["a"],"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":-1,"reasons":["a"],"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":80,"reasons":null,"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":80,"reasons":[""],"gaps":[],"recommend":true}""")]
    [InlineData("""{"score":80,"reasons":["a"],"gaps":[],"recommend":true} trailing""")]
    public void TC28_MatchContract_RejectsBadAnswers(string? json)
    {
        var p = MatchResultSchema.Contract.Parse(json);
        Assert.False(p.IsValid);
        Assert.NotEmpty(p.Errors);
        Assert.Null(p.Value);
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC29_MatchContract_Boundaries()
    {
        static string J(int score, int reasons, int len) =>
            $$"""{"score":{{score}},"reasons":[{{string.Join(",", Enumerable.Repeat($"\"{new string('x', len)}\"", reasons))}}],"gaps":[],"recommend":false}""";

        Assert.True(MatchResultSchema.Contract.Parse(J(0, 0, 1)).IsValid);
        Assert.True(MatchResultSchema.Contract.Parse(J(100, 20, 500)).IsValid);
        Assert.False(MatchResultSchema.Contract.Parse(J(100, 21, 5)).IsValid);
        Assert.False(MatchResultSchema.Contract.Parse(J(100, 1, 501)).IsValid);
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC30_TailoringContracts_EnforceEvidenceRule()
    {
        var sa = TailoringSchemas.ScreeningAnswer;
        Assert.False(sa.Parse("""{"question":"q","answer":"yes","sourceEvidence":null}""").IsValid);
        Assert.False(sa.Parse("""{"question":"q","answer":"yes","sourceEvidence":""}""").IsValid);
        Assert.True(sa.Parse("""{"question":"q","answer":"yes","sourceEvidence":"CV line 3"}""").IsValid);
        Assert.True(sa.Parse("""{"question":"q","answer":null,"sourceEvidence":null}""").IsValid);
        Assert.False(sa.Parse("""{"question":"","answer":null,"sourceEvidence":null}""").IsValid);

        var cv = TailoringSchemas.TailoredCv;
        Assert.True(cv.Parse("""{"summary":"s","highlights":["h"],"skills":["k"]}""").IsValid);
        Assert.False(cv.Parse("""{"summary":"","highlights":[],"skills":[]}""").IsValid);
        Assert.False(cv.Parse("""{"summary":"s","highlights":[],"skills":[],"invented":"x"}""").IsValid);

        Assert.True(TailoringSchemas.NeedsHuman(new ScreeningAnswer("q", null, null)));
        Assert.False(TailoringSchemas.NeedsHuman(new ScreeningAnswer("q", "a", "e")));
        Assert.Throws<ArgumentNullException>(() => TailoringSchemas.NeedsHuman(null!));
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC31_SchemaJson_IsClosedAndRequiresEveryMember()
    {
        foreach (var json in new[] { MatchResultSchema.Contract.SchemaJson, TailoringSchemas.TailoredCv.SchemaJson, TailoringSchemas.ScreeningAnswer.SchemaJson })
        {
            var root = JsonNode.Parse(json)!.AsObject();
            Assert.Equal("object", root["type"]!.GetValue<string>());
            Assert.False(root["additionalProperties"]!.GetValue<bool>());
            var props = root["properties"]!.AsObject().Select(kv => kv.Key).OrderBy(x => x).ToArray();
            var required = root["required"]!.AsArray().Select(x => x!.GetValue<string>()).OrderBy(x => x).ToArray();
            Assert.Equal(props, required);
        }

        Assert.Equal("match_result", MatchResultSchema.Contract.Name);
        Assert.Matches("^[A-Za-z0-9_]+$", TailoringSchemas.TailoredCv.Name);
        Assert.Matches("^[A-Za-z0-9_]+$", TailoringSchemas.ScreeningAnswer.Name);
    }

    [Fact, Trait("REQ", "F1.4-BR2")]
    public void TC31b_Contract_RequiresName()
    {
        Assert.ThrowsAny<ArgumentException>(() => new AIJsonContract<MatchResult>(" "));
    }

    [Fact, Trait("REQ", "F1.4-AC2")]
    public void TC32_AllTwelveProviderInterfacesExist()
    {
        var names = new[]
        {
            "IAgentService", "IAIProvider", "IJobSource", "ICvProfileService", "IMatchEngine", "IContentGenerator",
            "IApplicationChannel", "IBrowserAutomationService", "ICredentialVault", "IEntitlementService",
            "IApplicationTracker", "INotificationService",
        };
        var types = typeof(IAIProvider).Assembly.GetTypes().Where(t => t.IsInterface).ToLookup(t => t.Name);
        foreach (var n in names)
        {
            Assert.True(types.Contains(n), $"Interface {n} is not defined in the Application assembly.");
        }
    }
}
