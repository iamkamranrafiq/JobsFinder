using JobsFinder.Domain.Common;
using JobsFinder.Domain.Tenants;

namespace JobsFinder.Domain.BackgroundJobs;

/// <summary>
/// One unit of background work in the durable, Postgres-backed queue (F1.3): what to run (its type and payload), for which
/// tenant, and where it is. It is stored in the same save as the work it stands for, so nothing queued is lost. A job that
/// a stop or a crash leaves <see cref="BackgroundJobState.Running"/> goes back to the queue with its original
/// <see cref="CreatedAt"/>, so it is resumed before newer work (F1.3-AC1). The queue makes the same changes with
/// set-based updates; these methods are the rules those updates follow.
/// </summary>
public sealed class BackgroundJob : ITenantOwned
{
    /// <summary>A payload names the work (ids), never carries its data.</summary>
    public const int MaxPayloadLength = 2000;

    // Required by EF Core; real instances go through Enqueue.
    private BackgroundJob()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The tenant the job runs for, set by the server on first save (F1.2-BR1).</summary>
    public Guid TenantId { get; private set; }

    public BackgroundJobType Type { get; private set; }

    /// <summary>A JSON object that tells the job's type which work to do.</summary>
    public string Payload { get; private set; } = string.Empty;

    public BackgroundJobState State { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When a worker last claimed the job.</summary>
    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public bool IsFinished => State is BackgroundJobState.Succeeded or BackgroundJobState.Failed;

    public static BackgroundJob Enqueue(BackgroundJobType type, string payload, DateTimeOffset now)
    {
        if (!Enum.IsDefined(type))
        {
            throw new DomainException($"Unknown background job type {type}.");
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new DomainException("A background job needs a payload.");
        }

        if (payload.Length > MaxPayloadLength)
        {
            throw new DomainException($"A background job payload has at most {MaxPayloadLength} characters.");
        }

        return new BackgroundJob
        {
            Id = Guid.CreateVersion7(),
            Type = type,
            Payload = payload,
            State = BackgroundJobState.Queued,
            CreatedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime()),
        };
    }

    /// <summary>A worker has claimed the job.</summary>
    public void Start(DateTimeOffset now)
    {
        if (State != BackgroundJobState.Queued)
        {
            throw new DomainException("Only a queued job can start.");
        }

        State = BackgroundJobState.Running;
        StartedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }

    /// <summary>Puts a job whose worker stopped or crashed back in the queue, in its old place (F1.3-AC1).</summary>
    public void Requeue()
    {
        if (State != BackgroundJobState.Running)
        {
            throw new DomainException("Only a running job goes back to the queue.");
        }

        State = BackgroundJobState.Queued;
    }

    public void Succeed(DateTimeOffset now) => Finish(BackgroundJobState.Succeeded, now);

    public void Fail(DateTimeOffset now) => Finish(BackgroundJobState.Failed, now);

    private void Finish(BackgroundJobState state, DateTimeOffset now)
    {
        if (State != BackgroundJobState.Running)
        {
            throw new DomainException("Only a running job can finish.");
        }

        State = state;
        CompletedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }
}
