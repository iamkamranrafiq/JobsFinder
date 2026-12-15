using JobsFinder.Application.Applying;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Domain.Applying;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.UnitTests.Application.Applying;
using JobsFinder.UnitTests.Application.Cv;
using JobsFinder.UnitTests.Application.Sourcing;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.Cycles;

/// <summary>The loop stages (F0.4 NFR), with the real applier and a fake browser.</summary>
[Trait("REQ", "F0.4-NFR")]
public sealed class RunCycleHandlerTests
{
    private const string ApplyUrl = "https://job-boards.greenhouse.io/acme/jobs/1";

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly FormField Email = Form.Field("Email", required: true);
    private static readonly FormField Cv = Form.Field("Resume", FormFieldKind.File, required: true);

    private readonly FakeSourcingStore _postings = new();
    private readonly FakeCvRepository _cvs = new();
    private readonly FakeApplyRunRepository _runs = new();
    private readonly FakeCycleRepository _cycles = new();
    private readonly StageRecordingUnitOfWork _unitOfWork;

    public RunCycleHandlerTests() => _unitOfWork = new StageRecordingUnitOfWork(_cycles);

    [Fact]
    public async Task HandleAsync_RunsLoadApplyRecordInOrder_F0_4_NFR()
    {
        var cycle = Seed();
        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));

        await HandleAsync(browser, cycle.Id);

        // Apply is visible before the browser opens; the run is stored in Apply; the outcome comes with Record.
        Assert.Equal(
            [(CycleStatus.Running, CycleStage.Apply), (CycleStatus.Running, CycleStage.Apply), (CycleStatus.Prepared, CycleStage.Record)],
            _unitOfWork.Saves);
        Assert.Single(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC1")]
    public async Task HandleAsync_PreparedRun_CompletesPreparedWithTheRun_F0_4_AC1()
    {
        var cycle = Seed();

        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv))), cycle.Id);

        var run = Assert.Single(_runs.Runs);
        Assert.Equal((CycleStatus.Prepared, (CycleReason?)null, (Guid?)run.Id), (cycle.Status, cycle.Reason, cycle.ApplyRunId));
        Assert.Equal(Now, cycle.CompletedAt);
        Assert.Single(_runs.Screenshots);
    }

    [Theory]
    [InlineData(ApplyReason.Captcha)]
    [InlineData(ApplyReason.LoginWall)]
    [Trait("REQ", "F0.4-AC2")]
    public async Task HandleAsync_HandOffRun_CompletesNeedsYouWithTheReason_F0_4_AC2(ApplyReason reason)
    {
        var cycle = Seed();

        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.HandOff(reason))), cycle.Id);

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReasons.From(reason)), (cycle.Status, cycle.Reason));
        Assert.Equal(_runs.Runs.Single().Id, cycle.ApplyRunId);
    }

    [Fact]
    [Trait("REQ", "F0.4-AC2")]
    public async Task HandleAsync_UnknownRequiredField_CompletesNeedsYouUnknownField_F0_4_AC2()
    {
        var cycle = Seed();

        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv, Form.Field("Favourite colour", required: true)))), cycle.Id);

        Assert.Equal((CycleStatus.NeedsYou, (CycleReason?)CycleReason.UnknownField), (cycle.Status, cycle.Reason));
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task HandleAsync_FailedRun_CompletesFailedWithTheReason_F0_4_BR2()
    {
        var cycle = Seed();
        var browser = new FakeBrowser(new FakeFormSession());
        browser.Failures.Enqueue(new BrowserAutomationException(ApplyReason.BrowserUnavailable));

        await HandleAsync(browser, cycle.Id);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.BrowserUnavailable), (cycle.Status, cycle.Reason));
        Assert.Equal(_runs.Runs.Single().Id, cycle.ApplyRunId);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task HandleAsync_NotAGreenhouseUrl_CompletesFailedUrlNotAllowed_F0_4_BR2()
    {
        var cycle = Seed(url: "https://jobs.lever.co/acme/1");
        var browser = new FakeBrowser(new FakeFormSession());

        await HandleAsync(browser, cycle.Id);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.UrlNotAllowed), (cycle.Status, cycle.Reason));
        Assert.Empty(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task HandleAsync_PostingGoneAtLoad_FailsPostingNotFound_F0_4_BR2()
    {
        var cycle = Seed();
        _postings.Postings.Clear();
        var browser = new FakeBrowser(new FakeFormSession());

        await HandleAsync(browser, cycle.Id);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.PostingNotFound, CycleStage.Load), (cycle.Status, cycle.Reason, cycle.Stage));
        Assert.Empty(browser.Opened);
        Assert.Empty(_runs.Runs);
    }

    [Fact]
    [Trait("REQ", "F0.4-BR2")]
    public async Task HandleAsync_ProfileGoneAtLoad_FailsNoProfile_F0_4_BR2()
    {
        var cycle = Seed(withProfile: false);
        var browser = new FakeBrowser(new FakeFormSession());

        await HandleAsync(browser, cycle.Id);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.NoProfile), (cycle.Status, cycle.Reason));
        Assert.Empty(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    public async Task HandleAsync_Cancelled_StoresNoOutcome_F0_4_EDGE()
    {
        var cycle = Seed();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)) { Hangs = true }), cycle.Id, stop.Token));

        // Nothing more is stored: the cycle stays at the stage it was in, where it resumes (F1.3-AC1).
        Assert.Equal((CycleStatus.Running, CycleStage.Apply, (CycleReason?)null), (cycle.Status, cycle.Stage, cycle.Reason));
        Assert.Empty(_runs.Runs);
    }

    [Fact]
    [Trait("REQ", "F0.4-EDGE")]
    public async Task HandleAsync_StoppedAfterTheRunIsStored_StillStoresTheOutcome_F0_4_EDGE()
    {
        var cycle = Seed();
        using var stop = new CancellationTokenSource();

        // Saves: Apply begins, then the apply run. The stop comes right after the run is stored.
        _unitOfWork.AfterSave = count =>
        {
            if (count == 2)
            {
                stop.Cancel();
            }
        };

        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv))), cycle.Id, stop.Token);

        var run = Assert.Single(_runs.Runs);
        Assert.Equal((CycleStatus.Prepared, (Guid?)run.Id), (cycle.Status, cycle.ApplyRunId));
        Assert.Equal((CycleStatus.Prepared, CycleStage.Record), _unitOfWork.Saves[^1]);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task HandleAsync_QueuedCycle_StartsItAndStoresEachStageBoundary_F1_3_BR3()
    {
        var cycle = Seed(start: false);
        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));

        await HandleAsync(browser, cycle.Id);

        // Started (nothing completed), Load completed, the run stored in Apply, then Record with the outcome.
        Assert.Equal(
            [
                (CycleStatus.Running, CycleStage.Load),
                (CycleStatus.Running, CycleStage.Apply),
                (CycleStatus.Running, CycleStage.Apply),
                (CycleStatus.Prepared, CycleStage.Record),
            ],
            _unitOfWork.Saves);
        Assert.Equal(Now, cycle.StartedAt);
        Assert.Single(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task HandleAsync_RunningAtApply_SkipsLoadAndCompletes_F1_3_AC1()
    {
        // As a worker killed during Apply leaves it: Load has completed, Apply has not.
        var cycle = Seed();
        cycle.EnterStage(CycleStage.Apply);
        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));

        await HandleAsync(browser, cycle.Id);

        // No Load and no "Apply begins" save again: only the run stored in Apply, then the outcome.
        Assert.Equal([(CycleStatus.Running, CycleStage.Apply), (CycleStatus.Prepared, CycleStage.Record)], _unitOfWork.Saves);
        Assert.Equal((CycleStatus.Prepared, (Guid?)_runs.Runs.Single().Id), (cycle.Status, cycle.ApplyRunId));
        Assert.Single(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task HandleAsync_RunningAtLoad_ResumesThereAndCompletes_F1_3_AC1()
    {
        // As a worker killed during Load leaves it: started, nothing completed.
        var startedAt = Now.AddMinutes(-5);
        var cycle = Seed(start: false);
        cycle.Start(startedAt);

        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv))), cycle.Id);

        Assert.Equal(
            [(CycleStatus.Running, CycleStage.Apply), (CycleStatus.Running, CycleStage.Apply), (CycleStatus.Prepared, CycleStage.Record)],
            _unitOfWork.Saves);
        Assert.Equal((CycleStatus.Prepared, startedAt), (cycle.Status, cycle.StartedAt));
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task HandleAsync_StoppedDuringApply_ThenRunAgain_ResumesApplyAndCompletes_F1_3_AC1()
    {
        var cycle = Seed(start: false);
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)) { Hangs = true }), cycle.Id, stop.Token));
        }

        // What the stop left stored: Load completed, Apply not, no outcome.
        Assert.Equal([(CycleStatus.Running, CycleStage.Load), (CycleStatus.Running, CycleStage.Apply)], _unitOfWork.Saves);
        Assert.Equal((CycleStatus.Running, CycleStage.Apply, (CycleReason?)null), (cycle.Status, cycle.Stage, cycle.Reason));
        _unitOfWork.Saves.Clear();

        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));
        await HandleAsync(browser, cycle.Id);

        Assert.Equal([(CycleStatus.Running, CycleStage.Apply), (CycleStatus.Prepared, CycleStage.Record)], _unitOfWork.Saves);
        Assert.Equal((CycleStatus.Prepared, (Guid?)_runs.Runs.Single().Id), (cycle.Status, cycle.ApplyRunId));
        Assert.Single(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task HandleAsync_FinishedCycle_DoesNothing_F1_3_BR3()
    {
        // The outcome was stored, but the worker stopped before it closed the job: the job runs again and finds it done.
        var cycle = Seed();
        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv))), cycle.Id);
        var saves = _unitOfWork.Saves.Count;
        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));

        await HandleAsync(browser, cycle.Id);

        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Empty(browser.Opened);
        Assert.Equal(saves, _unitOfWork.Saves.Count);
        Assert.Single(_runs.Runs);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task FailAsync_RunningCycle_FailsUnexpected_F1_3_BR3()
    {
        var cycle = Seed();
        cycle.EnterStage(CycleStage.Apply);

        await Handler(new FakeBrowser(new FakeFormSession())).FailAsync(cycle.Id, CancellationToken.None);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected, (DateTimeOffset?)Now), (cycle.Status, cycle.Reason, cycle.CompletedAt));
        Assert.Equal([(CycleStatus.Failed, CycleStage.Apply)], _unitOfWork.Saves);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task FailAsync_FinishedOrUnknownCycle_ChangesNothing_F1_3_BR3()
    {
        var cycle = Seed();
        await HandleAsync(new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv))), cycle.Id);
        var saves = _unitOfWork.Saves.Count;
        var handler = Handler(new FakeBrowser(new FakeFormSession()));

        await handler.FailAsync(cycle.Id, CancellationToken.None);
        await handler.FailAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Equal(saves, _unitOfWork.Saves.Count);
    }

    [Fact]
    public async Task HandleAsync_UnknownCycle_DoesNothing_F0_4_NFR()
    {
        var browser = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)));

        await HandleAsync(browser, Guid.NewGuid());

        Assert.Empty(browser.Opened);
        Assert.Empty(_unitOfWork.Saves);
    }

    private Cycle Seed(string url = ApplyUrl, bool withProfile = true, bool start = true)
    {
        if (withProfile)
        {
            var document = CvDocument.Create("ada.pdf", CvFormat.Pdf, CvSamples.Bytes(), Now);
            _cvs.Add(document);
            _cvs.Add(CandidateProfile.CreateFromParse(document.Id, CvSamples.Profile().ToDomain(), Now));
        }

        var posting = JobPosting.Create("test", "1", "Acme", "Engineer", null, false, "Description", url, null, Now);
        _postings.Postings.Add(posting);

        var cycle = Cycle.Queue(posting.Id, Now);
        if (start)
        {
            cycle.Start(Now);
        }

        _cycles.Add(cycle);
        return cycle;
    }

    private Task HandleAsync(FakeBrowser browser, Guid cycleId, CancellationToken cancellationToken = default) =>
        Handler(browser).HandleAsync(cycleId, cancellationToken);

    private RunCycleHandler Handler(FakeBrowser browser)
    {
        var time = new FixedTimeProvider(Now);
        var prepare = new PrepareApplicationHandler(
            _postings,
            _cvs,
            _runs,
            _unitOfWork,
            browser,
            new PrepareApplicationValidator(),
            new ApplySettings { Budget = TimeSpan.FromSeconds(30), RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero], QuietTime = TimeSpan.Zero, MaxSettleTime = TimeSpan.FromMilliseconds(500) },
            time,
            NullLogger<PrepareApplicationHandler>.Instance);

        return new RunCycleHandler(_cycles, _postings, _cvs, prepare, _unitOfWork, time, NullLogger<RunCycleHandler>.Instance);
    }
}
