namespace JobsFinder.Application.Abstractions;

/// <summary>
/// Tells a failure of the database that passes (it is down, restarting or unreachable) from an error in the work itself.
/// Implemented in Infrastructure, which knows the database driver. The worker defers a job that hit a transient failure
/// and resumes it once the database answers instead of failing it (F1.3 edge case "database unavailable"); the attempt
/// it cut off still counts, so a job that always hits one is dead-lettered in the end (F1.3-BR2).
/// </summary>
public interface ITransientFailureDetector
{
    bool IsTransient(Exception exception);
}
