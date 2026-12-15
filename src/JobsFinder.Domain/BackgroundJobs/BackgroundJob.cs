using JobsFinder.Domain.Common;
using JobsFinder.Domain.Tenants;

namespace JobsFinder.Domain.BackgroundJobs;

/// <summary>
/// One unit of background work in the durable, Postgres-backed queue (F1.3): what to run (its type and payload), for which
/// tenant, and where it is. It is stored in the same save as the work it stands for, so nothing queued is lost. A job that
/// a stop or a crash leaves <see cref="BackgroundJobState.Running"/> goes back to the queue with its original
/// <see cref="CreatedAt"/>, so it is resumed before newer work (F1.3-AC1). Every start is an attempt; a job gets
/// <see cref="MaxAttempts"/> of them, with a growing wait before each retry, and is then dead-lettered with its error
/// (F1.3-BR2). The queue makes the same changes with set-based updates; these methods are the rules those updates follow.
/// </summary>
public sealed class BackgroundJob : ITenantOwned
{
    /// <summary>A payload names the work (ids), never carries its data.</summary>
    public const int MaxPayloadLength = 2000;

    /// <summary>How many times a job is started before it is dead-lettered (F1.3-BR2).</summary>
    public const int MaxAttempts = 3;

    /// <summary>The longest <see cref="LastError"/>: exception types and messages, never a stack trace.</summary>
    public const int MaxErrorLength = 2000;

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

    /// <summary>
    /// How many times a worker has started the job, counting a start that a crash or a lost database cut off; a graceful
    /// stop gives its attempt back (F1.3-BR2).
    /// </summary>
    public int Attempts { get; private set; }

    /// <summary>A queued job is not started before this time; null: as soon as a worker is free (F1.3-BR2).</summary>
    public DateTimeOffset? NextRunAt { get; private set; }

    /// <summary>
    /// The error of the last attempt that failed. On a dead-lettered (<see cref="BackgroundJobState.Failed"/>) job it is
    /// why the queue gave up on it, for the operator (F1.3-AC2).
    /// </summary>
    public string? LastError { get; private set; }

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

    /// <summary>A worker has claimed the job: its next attempt begins (F1.3-BR2).</summary>
    public void Start(DateTimeOffset now)
    {
        if (State != BackgroundJobState.Queued)
        {
            throw new DomainException("Only a queued job can start.");
        }

        if (NextRunAt is { } due && now < due)
        {
            throw new DomainException("A job waiting for its retry cannot start before its next run time.");
        }

        State = BackgroundJobState.Running;
        StartedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
        Attempts++;
    }

    /// <summary>
    /// Puts a job whose worker crashed, lost the database or could not release it back in the queue, in its old place
    /// (F1.3-AC1). The attempt it was on counts (F1.3-BR2).
    /// </summary>
    public void Requeue()
    {
        EnsureRunning("Only a running job goes back to the queue.");
        State = BackgroundJobState.Queued;
    }

    /// <summary>
    /// Puts a job whose worker was stopped back in the queue, in its old place. A stop is not a failure, so the attempt it
    /// was on does not count (F1.3-BR2).
    /// </summary>
    public void Release()
    {
        EnsureRunning("Only a running job can be released.");
        State = BackgroundJobState.Queued;
        Attempts = Math.Max(0, Attempts - 1);
    }

    /// <summary>
    /// The attempt failed and the job has attempts left: it goes back to the queue, in its old place, and waits until
    /// <paramref name="nextRunAt"/> (F1.3-BR2).
    /// </summary>
    public void Retry(string error, DateTimeOffset nextRunAt)
    {
        EnsureRunning("Only a running job can be retried.");
        if (Attempts >= MaxAttempts)
        {
            throw new DomainException($"A job that has had its {MaxAttempts} attempts is dead-lettered, not retried.");
        }

        LastError = CheckError(error);
        State = BackgroundJobState.Queued;
        NextRunAt = StoragePrecision.ToMicroseconds(nextRunAt.ToUniversalTime());
    }

    public void Succeed(DateTimeOffset now)
    {
        EnsureRunning("Only a running job can finish.");
        State = BackgroundJobState.Succeeded;
        CompletedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }

    /// <summary>
    /// Dead-letters the job with <paramref name="error"/>: its attempts are used up, or running it again cannot help. It is
    /// never run again and waits for the operator (F1.3-AC2).
    /// </summary>
    public void Fail(string error, DateTimeOffset now)
    {
        EnsureRunning("Only a running job can finish.");
        LastError = CheckError(error);
        State = BackgroundJobState.Failed;
        CompletedAt = StoragePrecision.ToMicroseconds(now.ToUniversalTime());
    }

    private static string CheckError(string error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            throw new DomainException("A failed attempt records its error.");
        }

        if (error.Length > MaxErrorLength)
        {
            throw new DomainException($"A job's error has at most {MaxErrorLength} characters.");
        }

        return error;
    }

    private void EnsureRunning(string message)
    {
        if (State != BackgroundJobState.Running)
        {
            throw new DomainException(message);
        }
    }
}
