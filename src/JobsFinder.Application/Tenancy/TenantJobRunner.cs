using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.Application.Tenancy;

/// <summary>
/// The way a background worker runs a job on tenant data (F1.2-BR3). Every job gets its own scope, and its tenant is set
/// explicitly before the job is given that scope's services. A job without a tenant fails with
/// <see cref="MissingTenantContextException"/> before a scope (and so a database context) exists, so it touches no data
/// (F1.2-AC3). Work on shared data only (the job source fetch) needs no tenant and does not go through here.
/// </summary>
public sealed class TenantJobRunner(IServiceScopeFactory scopes)
{
    /// <summary>Runs <paramref name="job"/> in a new scope for <paramref name="tenantId"/>.</summary>
    /// <exception cref="MissingTenantContextException">
    /// <paramref name="tenantId"/> is missing, or the host's tenant context does not follow it. The job did not run.
    /// </exception>
    public Task RunAsync(
        Guid? tenantId, Func<IServiceProvider, CancellationToken, Task> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        return RunAsync<bool>(
            tenantId,
            async (services, ct) =>
            {
                await job(services, ct);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc cref="RunAsync(Guid?, Func{IServiceProvider, CancellationToken, Task}, CancellationToken)"/>
    public async Task<T> RunAsync<T>(
        Guid? tenantId, Func<IServiceProvider, CancellationToken, Task<T>> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (tenantId is not { } tenant || tenant == Guid.Empty)
        {
            throw new MissingTenantContextException(
                "A background job cannot run without a tenant context; it was not run.");
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<ITenantScope>().Use(tenant);

        // A host whose tenant context does not follow the scope (the API's, outside a request) would run the job for no
        // tenant or another one.
        if (services.GetRequiredService<ITenantContext>().TenantId != tenant)
        {
            throw new MissingTenantContextException(
                "This host's tenant context does not run background jobs for the tenant they name; the job was not run.");
        }

        return await job(services, cancellationToken);
    }
}
