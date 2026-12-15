using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;

namespace JobsFinder.UnitTests.Domain;

/// <summary>
/// The durable queue's job (F1.3): what can be queued and how a job moves, including back to the queue, its attempts and
/// its retries (BR2), and its dead letter (AC2).
/// </summary>
[Trait("REQ", "F1.3-AC1")]
public sealed class BackgroundJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private const string Payload = """{"cycleId":"0193b1f0-0000-7000-8000-000000000001"}""";

    [Fact]
    public void Enqueue_NewJob_IsQueuedWithItsTypeAndPayload_F1_3_AC1()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now.AddTicks(7));

        Assert.NotEqual(Guid.Empty, job.Id);
        Assert.Equal((BackgroundJobType.Cycle, Payload, BackgroundJobState.Queued), (job.Type, job.Payload, job.State));
        Assert.Equal(Now, job.CreatedAt);
        Assert.Null(job.StartedAt);
        Assert.Null(job.CompletedAt);
        Assert.False(job.IsFinished);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Enqueue_BlankPayload_Throws_F1_3_AC1(string payload) =>
        Assert.Throws<DomainException>(() => BackgroundJob.Enqueue(BackgroundJobType.Cycle, payload, Now));

    [Fact]
    public void Enqueue_PayloadOverTheLimit_Throws_F1_3_AC1()
    {
        var payload = new string('x', BackgroundJob.MaxPayloadLength + 1);

        Assert.Throws<DomainException>(() => BackgroundJob.Enqueue(BackgroundJobType.Cycle, payload, Now));
        Assert.Equal(BackgroundJob.MaxPayloadLength, BackgroundJob.Enqueue(BackgroundJobType.Cycle, payload[1..], Now).Payload.Length);
    }

    [Fact]
    public void Enqueue_UnknownType_Throws_F1_3_AC1() =>
        Assert.Throws<DomainException>(() => BackgroundJob.Enqueue((BackgroundJobType)99, Payload, Now));

    [Fact]
    public void Start_Queued_IsRunning_F1_3_AC1()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);

        job.Start(Now.AddSeconds(1));

        Assert.Equal((BackgroundJobState.Running, (DateTimeOffset?)Now.AddSeconds(1)), (job.State, job.StartedAt));
    }

    [Fact]
    public void Requeue_Running_GoesBackInItsOldPlace_F1_3_AC1()
    {
        // A job its worker left running (a stop or a crash) keeps its CreatedAt, so it is claimed before newer work.
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        job.Start(Now.AddSeconds(1));

        job.Requeue();

        Assert.Equal((BackgroundJobState.Queued, Now), (job.State, job.CreatedAt));
        job.Start(Now.AddSeconds(9));
        Assert.Equal(BackgroundJobState.Running, job.State);
    }

    [Fact]
    public void Succeed_Running_IsFinished_F1_3_AC1()
    {
        var job = Running();

        job.Succeed(Now.AddSeconds(5));

        Assert.Equal((BackgroundJobState.Succeeded, (DateTimeOffset?)Now.AddSeconds(5), true), (job.State, job.CompletedAt, job.IsFinished));
    }

    [Fact]
    public void Fail_Running_IsFinished_F1_3_AC1()
    {
        var job = Running();

        job.Fail("System.InvalidOperationException: A bug.", Now.AddSeconds(5));

        Assert.Equal((BackgroundJobState.Failed, (DateTimeOffset?)Now.AddSeconds(5), true), (job.State, job.CompletedAt, job.IsFinished));
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public void Fail_Running_IsDeadLetteredWithTheError_F1_3_AC2()
    {
        var job = Running();
        job.Retry("First error.", Now.AddSeconds(10));
        job.Start(Now.AddSeconds(10));

        job.Fail("Last error.", Now.AddSeconds(20));

        Assert.Equal((BackgroundJobState.Failed, "Last error.", 2), (job.State, job.LastError, job.Attempts));
        Assert.True(job.IsFinished);
    }

    [Theory]
    [Trait("REQ", "F1.3-AC2")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void Fail_WithoutAnError_Throws_F1_3_AC2(string? error)
    {
        var job = Running();

        Assert.Throws<DomainException>(() => job.Fail(error!, Now));
        Assert.Throws<DomainException>(() => job.Retry(error!, Now));
        Assert.Equal(BackgroundJobState.Running, job.State);
    }

    [Fact]
    [Trait("REQ", "F1.3-AC2")]
    public void Fail_ErrorOverTheLimit_Throws_F1_3_AC2()
    {
        var job = Running();
        var error = new string('e', BackgroundJob.MaxErrorLength + 1);

        Assert.Throws<DomainException>(() => job.Fail(error, Now));

        job.Fail(error[1..], Now);
        Assert.Equal(BackgroundJob.MaxErrorLength, job.LastError!.Length);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Start_CountsTheAttempt_F1_3_BR2()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        Assert.Equal((0, (DateTimeOffset?)null, (string?)null), (job.Attempts, job.NextRunAt, job.LastError));

        job.Start(Now);
        Assert.Equal(1, job.Attempts);

        job.Requeue();
        job.Start(Now.AddSeconds(1));
        Assert.Equal(2, job.Attempts);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Start_BeforeNextRunAt_Throws_F1_3_BR2()
    {
        var job = Running();
        job.Retry("An error.", Now.AddSeconds(10));

        Assert.Throws<DomainException>(() => job.Start(Now.AddSeconds(9)));

        job.Start(Now.AddSeconds(10));
        Assert.Equal((BackgroundJobState.Running, 2), (job.State, job.Attempts));
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Retry_WithAttemptsLeft_QueuesItForLaterWithTheError_F1_3_BR2()
    {
        var job = Running();

        job.Retry("System.InvalidOperationException: A bug.", Now.AddSeconds(10).AddTicks(7));

        Assert.Equal(BackgroundJobState.Queued, job.State);
        Assert.Equal((DateTimeOffset?)Now.AddSeconds(10), job.NextRunAt);
        Assert.Equal("System.InvalidOperationException: A bug.", job.LastError);
        Assert.Equal((1, Now, (DateTimeOffset?)null), (job.Attempts, job.CreatedAt, job.CompletedAt));
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Retry_OnTheLastAttempt_Throws_F1_3_BR2()
    {
        var job = Running();
        for (var attempt = 2; attempt <= BackgroundJob.MaxAttempts; attempt++)
        {
            job.Retry("An error.", Now);
            job.Start(Now);
        }

        Assert.Equal(BackgroundJob.MaxAttempts, job.Attempts);
        Assert.Throws<DomainException>(() => job.Retry("An error.", Now));
        Assert.Equal(BackgroundJobState.Running, job.State);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Release_GivesTheAttemptBack_F1_3_BR2()
    {
        var job = Running();

        job.Release();

        Assert.Equal((BackgroundJobState.Queued, 0, Now), (job.State, job.Attempts, job.CreatedAt));
        job.Start(Now.AddSeconds(1));
        Assert.Equal(1, job.Attempts);
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Requeue_KeepsTheAttempt_F1_3_BR2()
    {
        // A crash or a lost database cut the attempt off: unlike a stop, it counts.
        var job = Running();

        job.Requeue();

        Assert.Equal((BackgroundJobState.Queued, 1), (job.State, job.Attempts));
    }

    [Fact]
    [Trait("REQ", "F1.3-BR2")]
    public void Succeed_AfterAFailedAttempt_KeepsItsError_F1_3_BR2()
    {
        var job = Running();
        job.Retry("A passing error.", Now.AddSeconds(10));
        job.Start(Now.AddSeconds(10));

        job.Succeed(Now.AddSeconds(11));

        Assert.Equal((BackgroundJobState.Succeeded, 2, "A passing error."), (job.State, job.Attempts, job.LastError));
    }

    [Fact]
    public void Transitions_FromTheWrongState_Throw_F1_3_AC1()
    {
        var queued = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        Assert.Throws<DomainException>(queued.Requeue);
        Assert.Throws<DomainException>(queued.Release);
        Assert.Throws<DomainException>(() => queued.Retry("An error.", Now));
        Assert.Throws<DomainException>(() => queued.Succeed(Now));
        Assert.Throws<DomainException>(() => queued.Fail("An error.", Now));

        var running = Running();
        Assert.Throws<DomainException>(() => running.Start(Now));

        // A finished (or dead-lettered) job is never claimed, put back or retried again.
        var failed = Running();
        failed.Fail("An error.", Now);
        Assert.Throws<DomainException>(() => failed.Start(Now));
        Assert.Throws<DomainException>(failed.Requeue);
        Assert.Throws<DomainException>(failed.Release);
        Assert.Throws<DomainException>(() => failed.Retry("An error.", Now));
        Assert.Throws<DomainException>(() => failed.Succeed(Now));
    }

    private static BackgroundJob Running()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        job.Start(Now);
        return job;
    }
}
