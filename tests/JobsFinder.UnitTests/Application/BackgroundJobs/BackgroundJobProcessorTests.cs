using FluentValidation;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Cv;
using JobsFinder.Domain.Cycles;
using JobsFinder.Domain.Sourcing;
using JobsFinder.UnitTests.Application.Applying;
using JobsFinder.UnitTests.Application.Cv;
using JobsFinder.UnitTests.Application.Cycles;
using JobsFinder.UnitTests.Application.Sourcing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobsFinder.UnitTests.Application.BackgroundJobs;

/// <summary>
/// The worker side of the durable queue (F1.3) with the real cycle handler and applier, a fake browser and in-memory
/// stores that outlive each "worker", so a test can stop one worker and start the next on what it left behind.
/// </summary>
public sealed class BackgroundJobProcessorTests
{
    private const string ApplyUrl = "https://job-boards.greenhouse.io/acme/jobs/1";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly FormField Email = Form.Field("Email", required: true);
    private static readonly FormField Cv = Form.Field("Resume", FormFieldKind.File, required: true);

    private readonly FakeBackgroundJobRepository _jobs = new();
    private readonly FakeSourcingStore _postings = new();
    private readonly FakeCvRepository _cvs = new();
    private readonly FakeApplyRunRepository _runs = new();
    private readonly FakeCycleRepository _cycles = new();
    private readonly StageRecordingUnitOfWork _unitOfWork;

    public BackgroundJobProcessorTests() => _unitOfWork = new StageRecordingUnitOfWork(_cycles);

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task RunAsync_JobLeftRunningByAKill_IsPutBackAndResumedFromItsStage_F1_3_AC1()
    {
        // What a worker killed during Apply leaves: the job Running, the cycle at Apply with Load completed.
        var cycle = SeedCycle();
        cycle.Start(Now.AddMinutes(-1));
        cycle.EnterStage(CycleStage.Apply);
        var job = CycleJob.For(cycle.Id, Now.AddMinutes(-1));
        job.Start(Now.AddMinutes(-1));
        _jobs.Add(job);
        var browser = CompletingBrowser();

        var worker = await RunUntilIdleAsync(browser);

        Assert.Equal(1, _jobs.Requeues);
        Assert.Equal((CycleStatus.Prepared, CycleStage.Record), (cycle.Status, cycle.Stage));
        Assert.Equal(Now.AddMinutes(-1), cycle.StartedAt);
        Assert.Equal([(CycleStatus.Running, CycleStage.Apply), (CycleStatus.Prepared, CycleStage.Record)], _unitOfWork.Saves);
        Assert.Single(browser.Opened);
        Assert.Single(_runs.Runs);
        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Equal([Poll], worker.Waits);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC1")]
    public async Task RunAsync_StoppedMidJob_RecordsNothingAndTheNextWorkerResumesIt_F1_3_AC1()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        var hanging = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)) { Hangs = true });

        using (var first = new Worker(this, hanging))
        using (var stop = new CancellationTokenSource())
        {
            var running = first.Processor.RunAsync(Poll, MaxBackoff, stop.Token);
            await WaitUntilAsync(() => hanging.Opened.Count == 1);
            await stop.CancelAsync();
            await running;
        }

        // Not Failed(Interrupted): the cycle is at its stored stage and the job is still the worker's.
        Assert.Equal((CycleStatus.Running, CycleStage.Apply, (CycleReason?)null), (cycle.Status, cycle.Stage, cycle.Reason));
        Assert.Null(cycle.CompletedAt);
        Assert.Equal(BackgroundJobState.Running, job.State);
        Assert.Empty(_runs.Runs);

        await RunUntilIdleAsync(CompletingBrowser());

        Assert.Equal((CycleStatus.Prepared, CycleStage.Record), (cycle.Status, cycle.Stage));
        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Single(_runs.Runs);
    }

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public async Task RunAsync_QueueUnavailable_BacksOffExponentiallyThenRunsTheJob_F1_3_EDGE()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _jobs.Failures.Enqueue(new DatabaseUnavailableException());
        }

        var worker = await RunUntilIdleAsync(CompletingBrowser());

        // 1 s, 2 s, 4 s while the database is away, then the normal poll once the queue is empty again.
        Assert.Equal([Poll, Poll * 2, Poll * 4, Poll], worker.Waits);
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.Equal(BackgroundJobState.Succeeded, job.State);
    }

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public async Task RunAsync_DatabaseLostMidJob_DefersWithoutFailingAndResumesTheJob_F1_3_EDGE()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _cycles.LoadFailures.Enqueue(new DatabaseUnavailableException());

        var worker = await RunUntilIdleAsync(CompletingBrowser());

        // Backed off once, put the job back (a second requeue), and ran it to its end: nothing was recorded as failed.
        Assert.Equal([Poll, Poll], worker.Waits);
        Assert.Equal(2, _jobs.Requeues);
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
        Assert.DoesNotContain(_unitOfWork.Saves, s => s.Status == CycleStatus.Failed);
        Assert.Equal(BackgroundJobState.Succeeded, job.State);
    }

    [Fact]
    [Trait("REQ", "F1.2-AC3")]
    public async Task RunAsync_MissingTenantContext_FailsTheJobForGoodAndNeverResumesIt_F1_2_AC3()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _jobs.Tenants[job.Id] = Guid.Empty;
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser);

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.NotNull(job.CompletedAt);

        // A restart does not bring it back: it is not running, so it is not put back.
        await RunUntilIdleAsync(browser);

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal(CycleStatus.Queued, cycle.Status);
        Assert.Empty(browser.Opened);
        Assert.Empty(_unitOfWork.Saves);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task RunAsync_UnexpectedError_FailsTheCycleAsUnexpectedAndTheJob_F1_3_BR3()
    {
        // Only a stop or a lost database is resumed; an error in the work ends it.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Empty(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-NFR")]
    public async Task RunAsync_NoJob_LooksAgainAfterThePollInterval_F1_3_NFR()
    {
        using var worker = new Worker(this, CompletingBrowser());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        worker.Time.OnWait = () =>
        {
            if (worker.Time.Waits.Count == 3)
            {
                stop.Cancel();
            }
        };

        await worker.Processor.RunAsync(Poll, MaxBackoff, stop.Token);

        Assert.Equal([Poll, Poll, Poll], worker.Time.Waits);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(1000, 30)]
    [Trait("REQ", "F1.3-EDGE")]
    public void Backoff_DoublesFromTheFirstWaitUpToTheCap_F1_3_EDGE(int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), BackgroundJobProcessor.Backoff(failures, Poll, MaxBackoff));

    [Fact]
    [Trait("REQ", "F1.3-EDGE")]
    public void Backoff_BeforeAnyFailure_Throws_F1_3_EDGE() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BackgroundJobProcessor.Backoff(0, Poll, MaxBackoff));

    private static FakeBrowser CompletingBrowser() => new(new FakeFormSession(Form.Final(Email, Cv)));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, limit.Token);
        }
    }

    /// <summary>Starts a worker and stops it at its first wait once every job is finished.</summary>
    private async Task<RecordingTimeProvider> RunUntilIdleAsync(FakeBrowser browser)
    {
        using var worker = new Worker(this, browser);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        worker.Time.OnWait = () =>
        {
            if (_jobs.AllFinished)
            {
                stop.Cancel();
            }
        };

        await worker.Processor.RunAsync(Poll, MaxBackoff, stop.Token);
        Assert.True(_jobs.AllFinished, "The worker was stopped by the time limit before every job finished.");
        return worker.Time;
    }

    private Cycle SeedCycle()
    {
        var document = CvDocument.Create("ada.pdf", CvFormat.Pdf, CvSamples.Bytes(), Now);
        _cvs.Add(document);
        _cvs.Add(CandidateProfile.CreateFromParse(document.Id, CvSamples.Profile().ToDomain(), Now));

        var posting = JobPosting.Create("test", "1", "Acme", "Engineer", null, false, "Description", ApplyUrl, null, Now);
        _postings.Postings.Add(posting);

        var cycle = Cycle.Queue(posting.Id, Now);
        _cycles.Add(cycle);
        return cycle;
    }

    private BackgroundJob Enqueue(Cycle cycle)
    {
        var job = CycleJob.For(cycle.Id, Now);
        _jobs.Add(job);
        return job;
    }

    /// <summary>One worker: its own container and clock over the test's shared stores.</summary>
    private sealed class Worker : IDisposable
    {
        private readonly ServiceProvider _provider;

        public Worker(BackgroundJobProcessorTests test, FakeBrowser browser)
        {
            Time = new RecordingTimeProvider(Now);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            services.AddSingleton<IBackgroundJobRepository>(test._jobs);
            services.AddSingleton<ICycleRepository>(test._cycles);
            services.AddSingleton<IJobPostingRepository>(test._postings);
            services.AddSingleton<ICvRepository>(test._cvs);
            services.AddSingleton<IApplyRunRepository>(test._runs);
            services.AddSingleton<IUnitOfWork>(test._unitOfWork);
            services.AddSingleton<IBrowserAutomationService>(browser);
            services.AddSingleton<IValidator<PrepareApplicationCommand>>(new PrepareApplicationValidator());
            services.AddSingleton(new ApplySettings
            {
                Budget = TimeSpan.FromSeconds(30),
                RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
                QuietTime = TimeSpan.Zero,
                MaxSettleTime = TimeSpan.FromMilliseconds(500),
            });
            services.AddScoped<PrepareApplicationHandler>();
            services.AddScoped<RunCycleHandler>();
            services.AddScoped<FakeWorkerTenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<FakeWorkerTenantContext>());
            services.AddScoped<ITenantScope>(sp => sp.GetRequiredService<FakeWorkerTenantContext>());
            services.AddSingleton<TenantJobRunner>();
            services.AddSingleton<ITransientFailureDetector, FakeTransientFailureDetector>();
            services.AddSingleton<BackgroundJobProcessor>();
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            Processor = _provider.GetRequiredService<BackgroundJobProcessor>();
        }

        public RecordingTimeProvider Time { get; }

        public BackgroundJobProcessor Processor { get; }

        public void Dispose() => _provider.Dispose();
    }
}
