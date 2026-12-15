using JobsFinder.Application.BackgroundJobs;

namespace JobsFinder.Worker;

/// <summary>
/// The worker host's loop over the durable job queue (F1.3), off any request (F0.4-BR1). Cycle jobs are the only kind so
/// far, hence the name. Everything it does is <see cref="BackgroundJobProcessor"/>'s: a cycle that a stop or a crash cuts
/// off resumes from its stored stage when the worker starts again (F1.3-AC1), a database outage makes it back off and
/// resume without losing a job, and a job that fails is retried and then dead-lettered with its error (F1.3-BR2). It
/// assumes it is the only worker; several workers are F1.3-BR1 (JF-30).
/// </summary>
internal sealed class CycleWorker(BackgroundJobProcessor jobs, CycleWorkerSettings settings) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        jobs.RunAsync(settings.PollInterval, settings.MaxBackoff, settings.RetryDelay, stoppingToken);
}
