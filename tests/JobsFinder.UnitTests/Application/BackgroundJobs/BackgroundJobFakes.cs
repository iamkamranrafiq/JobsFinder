using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JobsFinder.Application.Abstractions;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.BackgroundJobs;

namespace JobsFinder.UnitTests.Application.BackgroundJobs;

/// <summary>
/// The job queue in memory. Every job belongs to <see cref="Tenant"/> unless <see cref="Tenants"/> says otherwise, as if
/// the server had stamped it. The queue's own statements (claim, requeue, release, retry, succeed, fail) can be made to
/// fail, one per call, whichever comes next or one by name. Each makes the change of the <see cref="BackgroundJob"/> method it is named after, from the state
/// that method allows, as the real statements do.
/// </summary>
internal sealed class FakeBackgroundJobRepository : IBackgroundJobRepository
{
    private readonly Lock _gate = new();

    public List<BackgroundJob> Jobs { get; } = [];

    public Guid Tenant { get; } = Guid.CreateVersion7();

    /// <summary>A different tenant for a job, by job id; <see cref="Guid.Empty"/> stands for "no tenant".</summary>
    public Dictionary<Guid, Guid> Tenants { get; } = [];

    /// <summary>A different stored type name for a job, by job id; the claim returns it as it is, as the real one does.</summary>
    public Dictionary<Guid, string> Types { get; } = [];

    /// <summary>Thrown by the next queue statements, one per statement; e.g. while the database is down.</summary>
    public ConcurrentQueue<Exception> Failures { get; } = new();

    /// <summary>Thrown by the next call of one statement only, by its method name; the others go through.</summary>
    public ConcurrentDictionary<string, Exception> StatementFailures { get; } = new();

    /// <summary>How many times running jobs were put back (calls that succeeded).</summary>
    public int Requeues { get; private set; }

    public bool AllFinished
    {
        get
        {
            lock (_gate)
            {
                return Jobs.All(j => j.IsFinished);
            }
        }
    }

    public void Add(BackgroundJob job)
    {
        lock (_gate)
        {
            Jobs.Add(job);
        }
    }

    public Task<ClaimedJob?> TryClaimNextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfFailing();
        lock (_gate)
        {
            var next = Jobs
                .Where(j => j.State == BackgroundJobState.Queued && (j.NextRunAt is null || j.NextRunAt <= now))
                .OrderBy(j => j.CreatedAt)
                .ThenBy(j => j.Id)
                .FirstOrDefault();
            next?.Start(now);
            return Task.FromResult(next is null
                ? null
                : new ClaimedJob(next.Id, Types.GetValueOrDefault(next.Id, next.Type.ToString()), TenantOf(next), next.Payload, next.Attempts, next.LastError));
        }
    }

    public Task<int> RequeueRunningAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfFailing();
        lock (_gate)
        {
            var running = Jobs.Where(j => j.State == BackgroundJobState.Running).ToList();
            running.ForEach(j => j.Requeue());
            Requeues++;
            return Task.FromResult(running.Count);
        }
    }

    public Task ReleaseAsync(Guid id, CancellationToken cancellationToken) => Change(id, j => j.Release(), cancellationToken);

    public Task RetryAsync(Guid id, string error, DateTimeOffset nextRunAt, CancellationToken cancellationToken) =>
        Change(
            id,
            j =>
            {
                if (j.Attempts < BackgroundJob.MaxAttempts)
                {
                    j.Retry(error, nextRunAt);
                }
            },
            cancellationToken);

    public Task SucceedAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        Change(id, j => j.Succeed(now), cancellationToken);

    public Task FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        Change(id, j => j.Fail(error, now), cancellationToken);

    /// <summary>Changes a running job, as the guarded statements do; a job in any other state is left as it is.</summary>
    private Task Change(
        Guid id, Action<BackgroundJob> change, CancellationToken cancellationToken, [CallerMemberName] string statement = "")
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfFailing(statement);
        lock (_gate)
        {
            var job = Jobs.Single(j => j.Id == id);
            if (job.State == BackgroundJobState.Running)
            {
                change(job);
            }
        }

        return Task.CompletedTask;
    }

    private Guid TenantOf(BackgroundJob job) => Tenants.TryGetValue(job.Id, out var tenant) ? tenant : Tenant;

    private void ThrowIfFailing([CallerMemberName] string statement = "")
    {
        if (Failures.TryDequeue(out var failure) || StatementFailures.TryRemove(statement, out failure))
        {
            throw failure;
        }
    }
}

/// <summary>A database failure that passes, as <see cref="FakeTransientFailureDetector"/> sees it.</summary>
internal sealed class DatabaseUnavailableException : Exception
{
    public DatabaseUnavailableException()
        : base("The database cannot be reached.")
    {
    }

    public DatabaseUnavailableException(string message)
        : base(message)
    {
    }

    public DatabaseUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal sealed class FakeTransientFailureDetector : ITransientFailureDetector
{
    public bool IsTransient(Exception exception) => exception is DatabaseUnavailableException;
}

/// <summary>The tenant context of a worker scope: no tenant until the job names one.</summary>
internal sealed class FakeWorkerTenantContext : ITenantContext, ITenantScope
{
    public Guid? TenantId { get; private set; }

    public void Use(Guid tenantId) => TenantId = tenantId;
}

/// <summary>
/// A clock whose waits end at once, and move its time on by as much, so a job that waits for its retry becomes due. It
/// notes every wait asked for, so a test sees the worker's poll and back-off delays, and calls <see cref="OnWait"/> after
/// each one, e.g. to stop the worker.
/// </summary>
internal sealed class RecordingTimeProvider(DateTimeOffset now) : TimeProvider
{
    private readonly ConcurrentQueue<TimeSpan> _waits = new();
    private readonly Lock _gate = new();
    private DateTimeOffset _now = now;

    public IReadOnlyList<TimeSpan> Waits => [.. _waits];

    public Action? OnWait { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _waits.Enqueue(dueTime);
        if (dueTime > TimeSpan.Zero)
        {
            lock (_gate)
            {
                _now += dueTime;
            }
        }

        OnWait?.Invoke();
        return new ImmediateTimer(callback, state);
    }

    private sealed class ImmediateTimer : ITimer
    {
        public ImmediateTimer(TimerCallback callback, object? state) =>
            ThreadPool.QueueUserWorkItem(_ => callback(state));

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
