using JobsFinder.Application.Abstractions;
using Npgsql;

namespace JobsFinder.Infrastructure.Persistence;

/// <summary>
/// A database failure that passes: Npgsql's own judgement (<see cref="NpgsqlException.IsTransient"/>: the server cannot
/// be reached, is restarting, or dropped the connection) or a timeout, anywhere in the chain of causes. EF Core wraps
/// save errors in <c>DbUpdateException</c>, so the inner exceptions are searched too. A constraint violation or any
/// other answer of a working server is not transient.
/// </summary>
internal sealed class NpgsqlTransientFailureDetector : ITransientFailureDetector
{
    public bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var pending = new Stack<Exception>([exception]);
        while (pending.TryPop(out var current))
        {
            if (current is NpgsqlException { IsTransient: true } or TimeoutException)
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Push(inner);
                }
            }
            else if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }
        }

        return false;
    }
}
