using JobsFinder.Application.Agent;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Entitlements;
using JobsFinder.Application.Matching;
using JobsFinder.Application.Notifications;
using JobsFinder.Application.Security;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tailoring;
using JobsFinder.Application.Tracking;

namespace JobsFinder.UnitTests.Fakes;

// Hand-written fakes for the provider ports of F1.4 (spec 3.9). IAIProvider, IJobSource and IBrowserAutomationService
// already have fakes next to their features (Application/Cv, Application/Sourcing, Application/Applying).

/// <summary>Shared by the fakes of one test: every port call in order, with the token it was given.</summary>
internal sealed class CallLog
{
    public List<string> Calls { get; } = [];

    public List<CancellationToken> Tokens { get; } = [];

    public void Add(string call, CancellationToken cancellationToken)
    {
        Calls.Add(call);
        Tokens.Add(cancellationToken);
    }
}

internal sealed class FakeAgentService : IAgentService
{
    public List<AgentCycleRequest> Requests { get; } = [];

    public Result<AgentCycleReport> Result { get; set; } =
        new AgentCycleReport(Guid.CreateVersion7(), 0, 0, 0, 0, 0, []);

    public Task<Result<AgentCycleReport>> RunCycleAsync(AgentCycleRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(request);
        return Task.FromResult(Result);
    }
}

internal sealed class FakeCvProfileService(CallLog? log = null) : ICvProfileService
{
    private readonly CallLog _log = log ?? new CallLog();

    public CandidateProfileSnapshot? Profile { get; set; } = new(Guid.CreateVersion7(), 3, CandidateProfileDataDto.Empty);

    public Task<CandidateProfileSnapshot?> GetActiveProfileAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        _log.Add("profile", cancellationToken);
        return Task.FromResult(Profile);
    }
}

/// <summary>Passes and scores postings by rule; by default every posting passes and scores 85.</summary>
internal sealed class FakeMatchEngine(CallLog? log = null) : IMatchEngine
{
    private readonly CallLog _log = log ?? new CallLog();

    public Func<SourcedPosting, bool> Passes { get; set; } = _ => true;

    public Func<SourcedPosting, int> ScoreFor { get; set; } = _ => 85;

    /// <summary>Thrown instead of scoring when it returns an exception for the posting.</summary>
    public Func<SourcedPosting, Exception?> FailsWith { get; set; } = _ => null;

    public List<SourcedPosting> Scored { get; } = [];

    public PreFilterResult PreFilter(SourcedPosting posting, CandidateProfileSnapshot profile)
    {
        _log.Calls.Add("prefilter:" + posting.ExternalId);
        return Passes(posting) ? PreFilterResult.Pass : PreFilterResult.Reject("rule");
    }

    public Task<MatchResult> ScoreAsync(SourcedPosting posting, CandidateProfileSnapshot profile, CancellationToken cancellationToken)
    {
        _log.Add("score:" + posting.ExternalId, cancellationToken);
        if (FailsWith(posting) is { } error)
        {
            return Task.FromException<MatchResult>(error);
        }

        Scored.Add(posting);
        return Task.FromResult(new MatchResult(ScoreFor(posting), ["skills match"], [], true));
    }
}

/// <summary>By default answers every question with evidence.</summary>
internal sealed class FakeContentGenerator(CallLog? log = null) : IContentGenerator
{
    private readonly CallLog _log = log ?? new CallLog();

    public IReadOnlyList<ScreeningAnswer> Answers { get; set; } =
        [new ScreeningAnswer("Notice period?", "One month", "preferences.noticePeriod")];

    /// <summary>Thrown instead of tailoring when it returns an exception for the posting.</summary>
    public Func<SourcedPosting, Exception?> FailsWith { get; set; } = _ => null;

    public Task<TailoredContent> TailorAsync(
        SourcedPosting posting,
        CandidateProfileSnapshot profile,
        MatchResult match,
        CancellationToken cancellationToken)
    {
        _log.Add("tailor:" + posting.ExternalId, cancellationToken);
        if (FailsWith(posting) is { } error)
        {
            return Task.FromException<TailoredContent>(error);
        }

        return Task.FromResult(new TailoredContent(new TailoredCv("Summary", ["Highlight"], ["C#"]), "Dear team", Answers));
    }
}

/// <summary>Handles every posting by default; prepares, and hands off when told to.</summary>
internal sealed class FakeApplicationChannel(string name = "fake-channel", CallLog? log = null) : IApplicationChannel
{
    private readonly CallLog _log = log ?? new CallLog();

    public string Name { get; } = name;

    public Func<SourcedPosting, bool> Handles { get; set; } = _ => true;

    public HandOffReason? HandOff { get; set; }

    /// <summary>Thrown instead of preparing when it returns an exception for the posting.</summary>
    public Func<SourcedPosting, Exception?> FailsWith { get; set; } = _ => null;

    public List<ApplicationDraft> Prepared { get; } = [];

    public bool CanHandle(SourcedPosting posting) => Handles(posting);

    public Task<PreparedApplication> PrepareAsync(ApplicationDraft draft, CancellationToken cancellationToken)
    {
        _log.Add("prepare:" + draft.Posting.ExternalId, cancellationToken);
        if (FailsWith(draft.Posting) is { } error)
        {
            return Task.FromException<PreparedApplication>(error);
        }

        Prepared.Add(draft);
        return Task.FromResult(new PreparedApplication(draft, Name, HandOff));
    }
}

/// <summary>In memory only; never logs or exposes what it holds.</summary>
internal sealed class FakeCredentialVault : ICredentialVault
{
    private readonly Dictionary<CredentialKey, string> _secrets = [];

    public Task StoreAsync(CredentialKey key, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _secrets[key] = secret;
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(CredentialKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_secrets.TryGetValue(key, out var secret) ? secret : null);
    }

    public Task<bool> DeleteAsync(CredentialKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_secrets.Remove(key));
    }
}

/// <summary>Counts scoring against a cap.</summary>
internal sealed class FakeEntitlementService(CallLog? log = null) : IEntitlementService
{
    private readonly CallLog _log = log ?? new CallLog();

    public int ScoringCap { get; set; } = int.MaxValue;

    public int ScoringUsed { get; private set; }

    public Task<EntitlementDecision> TryConsumeScoringAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        _log.Add("entitlement:scoring", cancellationToken);
        if (ScoringUsed >= ScoringCap)
        {
            return Task.FromResult(EntitlementDecision.Deny("scoring_cap_reached"));
        }

        ScoringUsed++;
        return Task.FromResult(EntitlementDecision.Allow);
    }
}

internal sealed class FakeApplicationTracker(CallLog? log = null) : IApplicationTracker
{
    private readonly CallLog _log = log ?? new CallLog();

    public List<ApplicationRecord> Records { get; } = [];

    public Task RecordAsync(ApplicationRecord record, CancellationToken cancellationToken)
    {
        _log.Add("record:" + record.PostingExternalId, cancellationToken);
        Records.Add(record);
        return Task.CompletedTask;
    }
}

internal sealed class FakeNotificationService(CallLog? log = null) : INotificationService
{
    private readonly CallLog _log = log ?? new CallLog();

    public List<AgentNotification> Notifications { get; } = [];

    public Task PublishAsync(AgentNotification notification, CancellationToken cancellationToken)
    {
        _log.Add("notify:" + notification.Kind, cancellationToken);
        Notifications.Add(notification);
        return Task.CompletedTask;
    }
}

/// <summary>A <see cref="IJobSource"/> that logs its calls into a shared <see cref="CallLog"/>.</summary>
internal sealed class LoggingJobSource(CallLog log, params SourcedPosting[] postings) : IJobSource
{
    public string Name => "fake-source";

    public Exception? Error { get; set; }

    public Task<JobSourceResult> FetchAsync(CancellationToken cancellationToken)
    {
        log.Add("collect", cancellationToken);
        return Error is null
            ? Task.FromResult(new JobSourceResult(postings, 0))
            : Task.FromException<JobSourceResult>(Error);
    }
}
