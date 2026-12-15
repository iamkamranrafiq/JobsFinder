using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Common;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.UnitTests.Application.BackgroundJobs;
using JobsFinder.UnitTests.Application.Cv;
using JobsFinder.UnitTests.Application.Sourcing;

namespace JobsFinder.UnitTests.Application.Cycles;

[Trait("REQ", "F0.4-BR1")]
public sealed class StartCycleHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeSourcingStore _postings = new();
    private readonly FakeCvRepository _cvs = new();
    private readonly FakeCycleRepository _cycles = new();
    private readonly FakeBackgroundJobRepository _jobs = new();
    private readonly FakeUnitOfWork _unitOfWork = new();

    [Fact]
    public async Task HandleAsync_PostingAndProfile_QueuesADryRunCycle_F0_4_BR1()
    {
        var posting = Seed();

        var result = await HandleAsync(posting.Id);

        var cycle = Assert.Single(_cycles.Cycles);
        Assert.Equal(1, _unitOfWork.SaveCount);
        Assert.Equal((CycleStatus.Queued, CycleMode.DryRun, posting.Id), (cycle.Status, cycle.Mode, cycle.JobPostingId));
        Assert.Equal((cycle.Id, CycleStatus.Queued, CycleStage.Queued), (result.Value!.Id, result.Value.Status, result.Value.Stage));
        Assert.Empty(result.Value.ScreenshotSteps);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task HandleAsync_PostingAndProfile_QueuesTheCycleAndItsJobInOneSave_F1_3_AC1()
    {
        var posting = Seed();
        var saved = new List<(int Cycles, int Jobs)>();
        var unitOfWork = new SnapshotUnitOfWork(() => saved.Add((_cycles.Cycles.Count, _jobs.Jobs.Count)));

        var result = await HandleAsync(posting.Id, unitOfWork);

        // Both are in the one save, so a queued cycle never lacks the job that runs it.
        Assert.Equal([(1, 1)], saved);
        var job = Assert.Single(_jobs.Jobs);
        Assert.Equal((BackgroundJobType.Cycle, BackgroundJobState.Queued, Now), (job.Type, job.State, job.CreatedAt));
        Assert.Equal(result.Value!.Id, CycleJob.ReadCycleId(job.Payload));
    }

    [Fact]
    public void Handler_CannotRunAnything_F0_4_BR1()
    {
        // Nothing that opens a browser or fills a form can reach the request thread.
        var parameters = typeof(StartCycleHandler).GetConstructors().Single().GetParameters().Select(p => p.ParameterType);

        Assert.DoesNotContain(typeof(IBrowserAutomationService), parameters);
        Assert.DoesNotContain(typeof(PrepareApplicationHandler), parameters);
        Assert.DoesNotContain(typeof(RunCycleHandler), parameters);
    }

    [Fact]
    public async Task HandleAsync_EmptyPostingId_IsAValidationError_F0_4_BR1()
    {
        var result = await HandleAsync(Guid.Empty);

        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Contains("JobPostingId", result.Error.Details!.Keys);
        Assert.Empty(_cycles.Cycles);
    }

    [Fact]
    public async Task HandleAsync_UnknownPosting_IsNotFound_F0_4_BR1()
    {
        Seed();

        var result = await HandleAsync(Guid.NewGuid());

        Assert.Equal(("posting_not_found", ErrorType.NotFound), (result.Error!.Code, result.Error.Type));
        Assert.Empty(_cycles.Cycles);
    }

    [Fact]
    public async Task HandleAsync_NoProfile_IsAConflict_F0_4_BR1()
    {
        var posting = Seed(withProfile: false);

        var result = await HandleAsync(posting.Id);

        Assert.Equal(("profile_missing", ErrorType.Conflict), (result.Error!.Code, result.Error.Type));
        Assert.Empty(_cycles.Cycles);
        Assert.Empty(_jobs.Jobs);
        Assert.Equal(0, _unitOfWork.SaveCount);
    }

    [Fact]
    public async Task HandleAsync_TwoRuns_QueuesBoth_F0_4_BR1()
    {
        var posting = Seed();

        await HandleAsync(posting.Id);
        await HandleAsync(posting.Id);

        Assert.Equal(2, _cycles.Cycles.Count(c => c.Status == CycleStatus.Queued));
    }

    [Fact]
    public async Task GetCycle_Unknown_IsNotFound_F0_4_AC1()
    {
        var result = await new GetCycleHandler(_cycles).HandleAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(("cycle_not_found", ErrorType.NotFound), (result.Error!.Code, result.Error.Type));
    }

    [Fact]
    public async Task GetCycleScreenshot_Missing_IsNotFound_F0_4_AC1()
    {
        var result = await new GetCycleScreenshotHandler(_cycles).HandleAsync(Guid.NewGuid(), 1, CancellationToken.None);

        Assert.Equal(("screenshot_not_found", ErrorType.NotFound), (result.Error!.Code, result.Error.Type));
    }

    private JobPosting Seed(bool withProfile = true)
    {
        if (withProfile)
        {
            var document = CvDocument.Create("ada.pdf", CvFormat.Pdf, CvSamples.Bytes(), Now);
            _cvs.Add(document);
            _cvs.Add(CandidateProfile.CreateFromParse(document.Id, CvSamples.Profile().ToDomain(), Now));
        }

        var posting = JobPosting.Create("test", "1", "Acme", "Engineer", null, false, "Description", "https://job-boards.greenhouse.io/acme/jobs/1", null, Now);
        _postings.Postings.Add(posting);
        return posting;
    }

    private Task<Result<CycleDto>> HandleAsync(Guid postingId, IUnitOfWork? unitOfWork = null) =>
        new StartCycleHandler(_postings, _cvs, _cycles, _jobs, unitOfWork ?? _unitOfWork, new StartCycleValidator(), new FixedTimeProvider(Now))
            .HandleAsync(new StartCycleCommand(postingId), CancellationToken.None);

    /// <summary>Lets a test see what was added by the time of each save.</summary>
    private sealed class SnapshotUnitOfWork(Action onSave) : IUnitOfWork
    {
        public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
        {
            onSave();
            return Task.FromResult(1);
        }
    }
}
