namespace JobsFinder.Domain.BackgroundJobs;

/// <summary>Where a background job is in the durable queue (F1.3). The last two are final.</summary>
public enum BackgroundJobState
{
    /// <summary>Waiting for a worker; also a job put back after its worker stopped or crashed.</summary>
    Queued = 0,

    /// <summary>Claimed by a worker. A job left here by a stop or a crash is resumed by the next worker start.</summary>
    Running = 1,

    /// <summary>The queue is done with it: the work ran to its end, or there was nothing left to do.</summary>
    Succeeded = 2,

    /// <summary>The work ended with an error that running it again would not fix.</summary>
    Failed = 3,
}
