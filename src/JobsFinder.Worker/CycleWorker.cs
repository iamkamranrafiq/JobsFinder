using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Tenancy;
using JobsFinder.Domain.Cycles;

namespace JobsFinder.Worker;

/// <summary>
/// Takes queued cycles from the database, oldest first, and runs them one at a time, off any request (F0.4-BR1).
/// On a graceful stop the running cycle is cancelled and stored as Failed(Interrupted). After a crash, the next start
/// fails every cycle that is still running, also as Interrupted (F0.4 edge case). That assumes one worker, which holds in
/// Phase 0; resuming and several workers are F1.3.
/// </summary>
internal sealed partial class CycleWorker(
    IServiceScopeFactory scopes,
    CycleWorkerSettings settings,
    TimeProvider timeProvider,
    ILogger<CycleWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RecordTimeout = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var swept = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            StartedCycle? next = null;
            try
            {
                // Until it has worked once: the database may not be up yet.
                swept = swept || await SweepAsync(stoppingToken);
                if (swept)
                {
                    next = await TryStartNextAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                LogQueueUnavailable(logger, e);
            }

            if (next is not null)
            {
                await RunAsync(next, stoppingToken);
                continue;
            }

            try
            {
                await Task.Delay(settings.PollInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task<bool> SweepAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var failed = await scope.ServiceProvider.GetRequiredService<ICycleRepository>()
            .FailRunningAsync(CycleReason.Interrupted, timeProvider.GetUtcNow(), stoppingToken);
        if (failed > 0)
        {
            LogSwept(logger, failed);
        }

        return true;
    }

    private async Task<StartedCycle?> TryStartNextAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICycleRepository>()
            .TryStartNextAsync(timeProvider.GetUtcNow(), stoppingToken);
    }

    private async Task RunAsync(StartedCycle started, CancellationToken stoppingToken)
    {
        var cycleId = started.Id;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            UseTenant(scope.ServiceProvider, started.TenantId);
            await scope.ServiceProvider.GetRequiredService<RunCycleHandler>().HandleAsync(cycleId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogInterrupted(logger, cycleId);
            await RecordFailureAsync(started, CycleReason.Interrupted);
        }
        catch (Exception e)
        {
            LogUnexpected(logger, e, cycleId);
            await RecordFailureAsync(started, CycleReason.Unexpected);
        }
    }

    /// <summary>In a new scope, because the failed one may hold unsaved changes. Never throws.</summary>
    private async Task RecordFailureAsync(StartedCycle started, CycleReason reason)
    {
        var cycleId = started.Id;
        using var timeout = new CancellationTokenSource(RecordTimeout);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            UseTenant(services, started.TenantId);
            var cycle = await services.GetRequiredService<ICycleRepository>().GetForUpdateAsync(cycleId, timeout.Token);
            if (cycle is null || cycle.IsFinished)
            {
                return;
            }

            cycle.Fail(reason, timeProvider.GetUtcNow());
            await services.GetRequiredService<IUnitOfWork>().SaveChangesAsync(timeout.Token);
        }
        catch (Exception e)
        {
            LogRecordFailed(logger, e, cycleId);
        }
    }

    /// <summary>
    /// F1.2: a cycle runs for the tenant that queued it, so it sees only that tenant's CV and stores its run there.
    /// </summary>
    private static void UseTenant(IServiceProvider services, Guid tenantId) =>
        services.GetRequiredService<ITenantScope>().Use(tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cycle {CycleId} was interrupted because the worker is stopping")]
    private static partial void LogInterrupted(ILogger logger, Guid cycleId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} cycles were still running when the worker started and are marked as interrupted")]
    private static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Cycle {CycleId} failed unexpectedly")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, Guid cycleId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The outcome of cycle {CycleId} could not be stored")]
    private static partial void LogRecordFailed(ILogger logger, Exception exception, Guid cycleId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The cycle queue could not be read; trying again")]
    private static partial void LogQueueUnavailable(ILogger logger, Exception exception);
}
