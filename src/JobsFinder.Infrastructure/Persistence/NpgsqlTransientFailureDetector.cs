using JobsFinder.Application.Abstractions;
using Npgsql;

namespace JobsFinder.Infrastructure.Persistence;

/// <summary>
/// A database failure that passes: Npgsql's own judgement (<see cref="NpgsqlException.IsTransient"/>: the server cannot
/// be reached, is restarting, dropped the connection or timed out), anywhere in the chain of causes. EF Core wraps save
/// errors in <c>DbUpdateException</c>, so the inner exceptions are searched too. A constraint violation or any other
/// answer of a working server is not transient, and neither is a timeout that did not come from the database (JF-28
/// review N2): Npgsql reports its own timeouts as transient already, and anything else is an error in the work, which is
/// retried and then dead-lettered with its real error (F1.3-BR2).
/// </summary>
internal sealed class NpgsqlTransientFailureDetector : ITransientFailureDetector
{
    public bool IsTransient(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var pending = new Stack<Exception>([exception]);
        while (pending.TryPop(out var current))
        {
            if (current is NpgsqlException { IsTransient: true })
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
