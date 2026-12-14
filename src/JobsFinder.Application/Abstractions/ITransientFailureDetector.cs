namespace JobsFinder.Application.Abstractions;

/// <summary>
/// Tells a failure of the database that passes (it is down, restarting or unreachable) from an error in the work itself.
/// Implemented in Infrastructure, which knows the database driver. The worker defers a job that hit a transient failure
/// and resumes it later instead of failing it (F1.3 edge case "database unavailable").
/// </summary>
public interface ITransientFailureDetector
{
    bool IsTransient(Exception exception);
}
