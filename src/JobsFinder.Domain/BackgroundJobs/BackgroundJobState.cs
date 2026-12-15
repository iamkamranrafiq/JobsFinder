namespace JobsFinder.Domain.BackgroundJobs;

/// <summary>Where a background job is in the durable queue (F1.3). The last two are final.</summary>
public enum BackgroundJobState
{
    /// <summary>
    /// Waiting for a worker: new, put back after its worker stopped or crashed, or waiting for its retry
    /// (<see cref="BackgroundJob.NextRunAt"/>).
    /// </summary>
    Queued = 0,

    /// <summary>Claimed by a worker. A job left here by a crash or a lost database is resumed by the next worker start.</summary>
    Running = 1,

    /// <summary>The queue is done with it: the work ran to its end, or there was nothing left to do.</summary>
    Succeeded = 2,

    /// <summary>
    /// Dead-lettered (F1.3-AC2): the queue gave up on the job after its <see cref="BackgroundJob.MaxAttempts"/> attempts,
    /// or at once when running it again cannot help. <see cref="BackgroundJob.LastError"/> says why. It is never run again
    /// and waits for the operator.
    /// </summary>
    Failed = 3,
}
