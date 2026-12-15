using System.Text;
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
/// stores that outlive each "worker", so a test can stop one worker and start the next on what it left behind. The clock
/// moves on by every wait, so a job waiting for its retry (F1.3-BR2) becomes due.
/// </summary>
public sealed class BackgroundJobProcessorTests
{
    private const string ApplyUrl = "https://job-boards.greenhouse.io/acme/jobs/1";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);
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
            var running = first.Processor.RunAsync(Poll, MaxBackoff, RetryDelay, stop.Token);
            await WaitUntilAsync(() => hanging.Opened.Count == 1);
            await stop.CancelAsync();
            await running;
        }

        // Not Failed(Interrupted): the cycle is at its stored stage. The job is back in the queue and the stop did not cost
        // it its attempt (F1.3-BR2, JF-29: before it, the job stayed Running until the next worker start).
        Assert.Equal((CycleStatus.Running, CycleStage.Apply, (CycleReason?)null), (cycle.Status, cycle.Stage, cycle.Reason));
        Assert.Null(cycle.CompletedAt);
        Assert.Equal((BackgroundJobState.Queued, 0), (job.State, job.Attempts));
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

        // Dead-lettered on its first attempt, with its error (F1.3-AC2): running it again cannot help.
        Assert.Equal(1, job.Attempts);
        Assert.StartsWith(typeof(MissingTenantContextException).FullName + ":", job.LastError, StringComparison.Ordinal);

        // A restart does not bring it back: it is not running, so it is not put back.
        await RunUntilIdleAsync(browser);

        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal(CycleStatus.Queued, cycle.Status);
        Assert.Empty(browser.Opened);
        Assert.Empty(_unitOfWork.Saves);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR3")]
    public async Task RunAsync_UnexpectedErrorOnEveryAttempt_FailsTheCycleAsUnexpectedAndTheJob_F1_3_BR3()
    {
        // A stop or a lost database is resumed; an error in the work ends it once its attempts are used up (F1.3-BR2,
        // JF-29: before it, the first error ended it).
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < BackgroundJob.MaxAttempts; i++)
        {
            _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        }

        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser);

        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Equal((BackgroundJobState.Failed, BackgroundJob.MaxAttempts), (job.State, job.Attempts));
        Assert.Empty(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_JobFailingThreeTimes_IsDeadLetteredWithTheError_F1_3_AC2()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        }

        var log = new RecordingLogger<BackgroundJobProcessor>();
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser, log);

        // Dead-lettered with the error, for the operator.
        Assert.Equal(BackgroundJobState.Failed, job.State);
        Assert.Equal(3, job.Attempts);
        Assert.Equal("System.InvalidOperationException: A bug.", job.LastError);

        // Exponential back-off: attempt 2 ran 10 s after attempt 1, attempt 3 20 s after attempt 2.
        Assert.Equal(Now + RetryDelay + (RetryDelay * 2), job.NextRunAt);
        Assert.Equal(job.NextRunAt, job.StartedAt);

        // The cycle was left as it was until the queue gave up on it; only then did it fail.
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Single(_unitOfWork.Saves, s => s.Status == CycleStatus.Failed);
        Assert.Empty(browser.Opened);

        // One failed-attempt warning per attempt, two retries, then one error line that names the job.
        Assert.Equal(3, log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("failed on attempt", StringComparison.Ordinal)));
        Assert.Equal(2, log.Entries.Count(e => e.Message.Contains($"{job.Id} (Cycle) runs attempt", StringComparison.Ordinal)));
        var deadLetter = Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(
            $"Background job {job.Id} (Cycle) is dead-lettered after 3 attempts: System.InvalidOperationException: A bug.",
            deadLetter.Message);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_FailsOnceThenSucceeds_IsRetriedAfterTheDelayAndResumesItsStage_F1_3_BR2()
    {
        // Killed during Apply once already (attempt 1), then attempt 2 fails: attempt 3 resumes Apply and completes.
        var cycle = SeedCycle();
        cycle.Start(Now.AddMinutes(-1));
        cycle.EnterStage(CycleStage.Apply);
        var job = CycleJob.For(cycle.Id, Now.AddMinutes(-1));
        job.Start(Now.AddMinutes(-1));
        _jobs.Add(job);
        _cycles.LoadFailures.Enqueue(new InvalidOperationException("A passing bug."));
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser);

        Assert.Equal(BackgroundJobState.Succeeded, job.State);
        Assert.Equal(3, job.Attempts);
        Assert.Equal("System.InvalidOperationException: A passing bug.", job.LastError);
        Assert.Equal(Now + (RetryDelay * 2), job.StartedAt);
        Assert.Equal((CycleStatus.Prepared, CycleStage.Record), (cycle.Status, cycle.Stage));
        Assert.Equal(Now.AddMinutes(-1), cycle.StartedAt);
        Assert.DoesNotContain(_unitOfWork.Saves, s => s.Status == CycleStatus.Failed);
        Assert.Single(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_RetryNotYetDue_NewerWorkRunsFirst_F1_3_BR2()
    {
        var older = SeedCycle();
        var olderJob = CycleJob.For(older.Id, Now.AddSeconds(-2));
        _jobs.Add(olderJob);
        var newer = SeedCycle();
        var newerJob = CycleJob.For(newer.Id, Now.AddSeconds(-1));
        _jobs.Add(newerJob);
        _cycles.LoadFailures.Enqueue(new InvalidOperationException("A passing bug."));

        await RunUntilIdleAsync(CompletingBrowser());

        // The older job failed first and waited 10 s; the newer one ran meanwhile.
        Assert.Equal((BackgroundJobState.Succeeded, 1, (DateTimeOffset?)Now), (newerJob.State, newerJob.Attempts, newerJob.StartedAt));
        Assert.Equal((BackgroundJobState.Succeeded, 2, (DateTimeOffset?)(Now + RetryDelay)), (olderJob.State, olderJob.Attempts, olderJob.StartedAt));
        Assert.Equal((CycleStatus.Prepared, CycleStatus.Prepared), (older.Status, newer.Status));
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_AlwaysLosingTheDatabase_IsDeadLetteredAfterThreeAttempts_F1_3_BR2()
    {
        // JF-28 left this retried forever: each lost database costs the attempt it cut off.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _cycles.LoadFailures.Enqueue(new DatabaseUnavailableException());
        }

        var browser = CompletingBrowser();

        var worker = await RunUntilIdleAsync(browser);

        // The worker backed off after each loss (1, 2, 4 s); the claim of attempt 4 gave up without running it.
        Assert.Equal([Poll, Poll * 2, Poll * 4, Poll], worker.Waits);
        Assert.Equal((BackgroundJobState.Failed, 4), (job.State, job.Attempts));
        Assert.Equal(
            "Gave up before attempt 4: the worker crashed or lost the database before it stored how attempt 3 ended.",
            job.LastError);
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Empty(browser.Opened);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_JobLeftRunningAfterItsLastAttempt_IsDeadLetteredWithoutRunningAgain_F1_3_BR2()
    {
        // JF-28 resumed this on every restart: a job whose third attempt was killed (it may be what crashes the worker).
        var cycle = SeedCycle();
        cycle.Start(Now.AddMinutes(-3));
        cycle.EnterStage(CycleStage.Apply);
        var job = CycleJob.For(cycle.Id, Now.AddMinutes(-3));
        job.Start(Now.AddMinutes(-3));
        job.Retry("System.InvalidOperationException: An earlier bug.", Now.AddMinutes(-2));
        job.Start(Now.AddMinutes(-2));
        job.Requeue();
        job.Start(Now.AddMinutes(-1));
        _jobs.Add(job);
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser);

        Assert.Empty(browser.Opened);
        Assert.Empty(_runs.Runs);
        Assert.Equal((BackgroundJobState.Failed, 4), (job.State, job.Attempts));
        Assert.Equal(
            "Gave up before attempt 4: the worker crashed or lost the database before it stored how attempt 3 ended. "
            + "Last stored error: System.InvalidOperationException: An earlier bug.",
            job.LastError);
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_StoppedMidJobThreeTimes_GivesTheAttemptBackEachTime_F1_3_BR2()
    {
        // A stop (a deploy, a restart) is not a failure: three of them do not use up the job's attempts.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var stops = 0; stops < 3; stops++)
        {
            var hanging = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)) { Hangs = true });
            using var worker = new Worker(this, hanging);
            using var stop = new CancellationTokenSource();
            var running = worker.Processor.RunAsync(Poll, MaxBackoff, RetryDelay, stop.Token);
            await WaitUntilAsync(() => hanging.Opened.Count == 1);
            await stop.CancelAsync();
            await running;

            Assert.Equal((BackgroundJobState.Queued, 0), (job.State, job.Attempts));
        }

        await RunUntilIdleAsync(CompletingBrowser());

        Assert.Equal((BackgroundJobState.Succeeded, 1, (string?)null), (job.State, job.Attempts, job.LastError));
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task RunAsync_UnreadablePayload_IsDeadLetteredAtOnceWithTheError_F1_3_AC2()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, "{}", Now);
        _jobs.Add(job);

        await RunUntilIdleAsync(CompletingBrowser());

        Assert.Equal((BackgroundJobState.Failed, 1), (job.State, job.Attempts));
        Assert.Equal("System.FormatException: A cycle job payload names a cycle.", job.LastError);
        Assert.Empty(_unitOfWork.Saves);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task RunAsync_UnknownJobType_IsDeadLetteredAtOnce_F1_3_AC2()
    {
        // A row a newer release queued, at the head of the queue: it is closed at once and the next job runs.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _jobs.Types[job.Id] = "MadeUpType";
        var next = SeedCycle();
        var nextJob = CycleJob.For(next.Id, Now.AddSeconds(1));
        _jobs.Add(nextJob);
        var browser = CompletingBrowser();

        var worker = await RunUntilIdleAsync(browser);

        Assert.Equal((BackgroundJobState.Failed, 1), (job.State, job.Attempts));
        Assert.Equal("System.NotSupportedException: Background job type 'MadeUpType' has no handler in this worker.", job.LastError);
        Assert.Equal(CycleStatus.Queued, cycle.Status);
        Assert.Equal((BackgroundJobState.Succeeded, CycleStatus.Prepared), (nextJob.State, next.Status));
        Assert.Single(browser.Opened);

        // No back-off: the queue was never taken for unavailable.
        Assert.Equal([Poll], worker.Waits);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_DatabaseLostDuringARelease_KeepsTheJobRunningAndTheAttemptCounts_F1_3_BR2()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _jobs.StatementFailures[nameof(IBackgroundJobRepository.ReleaseAsync)] = new DatabaseUnavailableException();
        var hanging = new FakeBrowser(new FakeFormSession(Form.Final(Email, Cv)) { Hangs = true });
        using (var worker = new Worker(this, hanging))
        using (var stop = new CancellationTokenSource())
        {
            var running = worker.Processor.RunAsync(Poll, MaxBackoff, RetryDelay, stop.Token);
            await WaitUntilAsync(() => hanging.Opened.Count == 1);
            await stop.CancelAsync();
            await running;
        }

        // As a kill leaves it: the stop could not give the attempt back.
        Assert.Empty(_jobs.StatementFailures);
        Assert.Equal((BackgroundJobState.Running, 1), (job.State, job.Attempts));
        Assert.Equal((CycleStatus.Running, CycleStage.Apply), (cycle.Status, cycle.Stage));

        // The next worker puts it back and resumes it.
        await RunUntilIdleAsync(CompletingBrowser());

        Assert.Equal((BackgroundJobState.Succeeded, 2), (job.State, job.Attempts));
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public async Task RunAsync_DatabaseLostDuringARetryWrite_PutsTheJobBackAndRunsItAgain_F1_3_BR2()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        _cycles.LoadFailures.Enqueue(new InvalidOperationException("A passing bug."));
        _jobs.StatementFailures[nameof(IBackgroundJobRepository.RetryAsync)] = new DatabaseUnavailableException();

        var worker = await RunUntilIdleAsync(CompletingBrowser());

        // The retry was never stored, neither its error nor its wait: the worker's own back-off (1 s) came instead of the
        // 10 s, then a second requeue and attempt 2.
        Assert.Empty(_jobs.StatementFailures);
        Assert.Equal([Poll, Poll], worker.Waits);
        Assert.Equal(2, _jobs.Requeues);
        Assert.Equal((BackgroundJobState.Succeeded, 2), (job.State, job.Attempts));
        Assert.Null(job.LastError);
        Assert.Null(job.NextRunAt);
        Assert.Equal(CycleStatus.Prepared, cycle.Status);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task RunAsync_DatabaseLostDuringADeadLetterWrite_DeadLettersAtTheNextClaim_F1_3_AC2()
    {
        // The last attempt failed and the cycle has recorded it, but the job itself could not be closed.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        }

        _jobs.StatementFailures[nameof(IBackgroundJobRepository.FailAsync)] = new DatabaseUnavailableException();
        var log = new RecordingLogger<BackgroundJobProcessor>();
        var browser = CompletingBrowser();

        await RunUntilIdleAsync(browser, log);

        // Put back and claimed once more, it is given up without running; the cycle's failure is recorded only once.
        Assert.Empty(_jobs.StatementFailures);
        Assert.Equal(2, _jobs.Requeues);
        Assert.Equal((BackgroundJobState.Failed, 4), (job.State, job.Attempts));
        Assert.Equal(
            "Gave up before attempt 4: the worker crashed or lost the database before it stored how attempt 3 ended. "
            + "Last stored error: System.InvalidOperationException: A bug.",
            job.LastError);
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Single(_unitOfWork.Saves, s => s.Status == CycleStatus.Failed);
        Assert.Empty(browser.Opened);

        // The operator is told once, when the dead letter is really stored.
        Assert.Single(log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task RunAsync_LastAttemptFails_AndRecordingTheCycleFailsForAMoment_DeadLettersOnlyOnceTheCycleHasFailed_F1_3_AC2()
    {
        // JF-28 review N1: the job is never closed while its cycle's failure can still be recorded.
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        }

        _cycles.LoadFailures.Enqueue(new DatabaseUnavailableException());

        await RunUntilIdleAsync(CompletingBrowser());

        // The give-up could not load the cycle, so the job stayed Running; the worker backed off, put it back (a second
        // requeue), and the next claim gave up again and recorded it.
        Assert.Equal(2, _jobs.Requeues);
        Assert.Equal((CycleStatus.Failed, (CycleReason?)CycleReason.Unexpected), (cycle.Status, cycle.Reason));
        Assert.Equal((BackgroundJobState.Failed, 4), (job.State, job.Attempts));
        Assert.EndsWith("Last stored error: System.InvalidOperationException: A bug.", job.LastError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public async Task RunAsync_LastAttemptFails_AndRecordingTheCycleFailsForGood_DeadLettersWithBothErrors_F1_3_AC2()
    {
        var cycle = SeedCycle();
        var job = Enqueue(cycle);
        for (var i = 0; i < 3; i++)
        {
            _cycles.LoadFailures.Enqueue(new InvalidOperationException("A bug."));
        }

        _cycles.LoadFailures.Enqueue(new InvalidOperationException("The cycle cannot be loaded."));
        var log = new RecordingLogger<BackgroundJobProcessor>();

        await RunUntilIdleAsync(CompletingBrowser(), log);

        // Its cycle may still look unfinished: the dead letter says so, for the operator.
        Assert.Equal((BackgroundJobState.Failed, 3), (job.State, job.Attempts));
        Assert.Equal(
            "System.InvalidOperationException: A bug. | Its work could not record the failure: "
            + "System.InvalidOperationException: The cycle cannot be loaded.",
            job.LastError);
        Assert.Equal(CycleStatus.Queued, cycle.Status);
        Assert.Equal(2, log.Entries.Count(e => e.Level == LogLevel.Error));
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

        await worker.Processor.RunAsync(Poll, MaxBackoff, RetryDelay, stop.Token);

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

    [Theory]
    [InlineData(1, 30, 10)]
    [InlineData(2, 30, 20)]
    [InlineData(3, 30, 30)]
    [InlineData(2, 1, 1)]
    [Trait("REQ", "F1.3-BR2")]
    public void RetryBackoff_DoublesPerAttempt_CappedByMaxBackoff_F1_3_BR2(int failedAttempt, int maxSeconds, int seconds) =>
        Assert.Equal(
            TimeSpan.FromSeconds(seconds),
            BackgroundJobProcessor.Backoff(failedAttempt, RetryDelay, TimeSpan.FromSeconds(maxSeconds)));

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public void Describe_ExceptionChain_GivesTypesAndMessagesWithinTheLimit_F1_3_AC2()
    {
        var chain = new InvalidOperationException("Outer.", new FormatException("Inner."));
        Assert.Equal("System.InvalidOperationException: Outer. ---> System.FormatException: Inner.", BackgroundJobProcessor.Describe(chain));

        var longOne = BackgroundJobProcessor.Describe(new InvalidOperationException(new string('x', BackgroundJob.MaxErrorLength * 2)));
        Assert.Equal(BackgroundJob.MaxErrorLength, longOne.Length);
        Assert.EndsWith("...", longOne, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public void Describe_NulOrHalfASurrogatePair_GivesTextPostgresCanStore_F1_3_AC2()
    {
        Assert.Equal(
            "System.InvalidOperationException: before after",
            BackgroundJobProcessor.Describe(new InvalidOperationException("before\0 after\0")));
        Assert.Equal(
            "System.InvalidOperationException: half \uFFFD.",
            BackgroundJobProcessor.Describe(new InvalidOperationException("half \uD83D.")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("REQ", "F1.3-AC2")]
    public void Describe_CutAtAnEmoji_NeverSplitsIt_F1_3_AC2(int shift)
    {
        // Whichever half of a pair the cut falls on: one of the two shifts puts it in the middle of an emoji.
        var message = new string('x', shift) + string.Concat(Enumerable.Repeat("\U0001F600", BackgroundJob.MaxErrorLength));

        var error = BackgroundJobProcessor.Describe(new InvalidOperationException(message));

        Assert.InRange(error.Length, BackgroundJob.MaxErrorLength - 1, BackgroundJob.MaxErrorLength);
        Assert.EndsWith("\U0001F600...", error, StringComparison.Ordinal);

        // What Npgsql does with a string: strict UTF-8, which throws for half a pair.
        Assert.NotEmpty(new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(error));
    }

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
    private async Task<RecordingTimeProvider> RunUntilIdleAsync(FakeBrowser browser, ILogger<BackgroundJobProcessor>? log = null)
    {
        using var worker = new Worker(this, browser, log);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        worker.Time.OnWait = () =>
        {
            if (_jobs.AllFinished)
            {
                stop.Cancel();
            }
        };

        await worker.Processor.RunAsync(Poll, MaxBackoff, RetryDelay, stop.Token);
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

        public Worker(BackgroundJobProcessorTests test, FakeBrowser browser, ILogger<BackgroundJobProcessor>? log = null)
        {
            Time = new RecordingTimeProvider(Now);
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            if (log is not null)
            {
                services.AddSingleton(log);
            }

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
