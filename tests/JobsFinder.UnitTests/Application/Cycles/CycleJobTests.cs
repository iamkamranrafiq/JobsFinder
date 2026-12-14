using JobsFinder.Application.Cycles;
using JobsFinder.Domain.BackgroundJobs;

namespace JobsFinder.UnitTests.Application.Cycles;

/// <summary>The job that runs a cycle (F1.3): its payload names the cycle and nothing else.</summary>
[Trait("REQ", "F1.3-AC1")]
public sealed class CycleJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void For_Cycle_IsAQueuedCycleJobThatNamesIt_F1_3_AC1()
    {
        var cycleId = Guid.CreateVersion7();

        var job = CycleJob.For(cycleId, Now);

        Assert.Equal((BackgroundJobType.Cycle, BackgroundJobState.Queued), (job.Type, job.State));
        Assert.Equal($$"""{"cycleId":"{{cycleId}}"}""", job.Payload);
        Assert.Equal(cycleId, CycleJob.ReadCycleId(job.Payload));
    }

    [Fact]
    public void ReadCycleId_AsPostgresReturnsJsonb_ReadsTheCycle_F1_3_AC1()
    {
        // jsonb comes back with its own spacing; the migration's backfill writes the same key.
        var cycleId = Guid.CreateVersion7();

        Assert.Equal(cycleId, CycleJob.ReadCycleId($$"""{"cycleId": "{{cycleId}}"}"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"cycleId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"cycleId":"abc"}""")]
    public void ReadCycleId_NotACyclePayload_ThrowsFormatException_F1_3_AC1(string payload) =>
        Assert.Throws<FormatException>(() => CycleJob.ReadCycleId(payload));
}
