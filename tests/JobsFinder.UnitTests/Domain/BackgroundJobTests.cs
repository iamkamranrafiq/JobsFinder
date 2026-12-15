using JobsFinder.Domain.BackgroundJobs;
using JobsFinder.Domain.Common;

namespace JobsFinder.UnitTests.Domain;

/// <summary>The durable queue's job (F1.3): what can be queued and how a job moves, including back to the queue.</summary>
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

        job.Fail(Now.AddSeconds(5));

        Assert.Equal((BackgroundJobState.Failed, (DateTimeOffset?)Now.AddSeconds(5), true), (job.State, job.CompletedAt, job.IsFinished));
    }

    [Fact]
    public void Transitions_FromTheWrongState_Throw_F1_3_AC1()
    {
        var queued = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        Assert.Throws<DomainException>(queued.Requeue);
        Assert.Throws<DomainException>(() => queued.Succeed(Now));
        Assert.Throws<DomainException>(() => queued.Fail(Now));

        var running = Running();
        Assert.Throws<DomainException>(() => running.Start(Now));

        // A finished job is never claimed or put back again.
        var failed = Running();
        failed.Fail(Now);
        Assert.Throws<DomainException>(() => failed.Start(Now));
        Assert.Throws<DomainException>(failed.Requeue);
        Assert.Throws<DomainException>(() => failed.Succeed(Now));
    }

    private static BackgroundJob Running()
    {
        var job = BackgroundJob.Enqueue(BackgroundJobType.Cycle, Payload, Now);
        job.Start(Now);
        return job;
    }
}
