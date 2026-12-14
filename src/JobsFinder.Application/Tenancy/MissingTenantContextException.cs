namespace JobsFinder.Application.Tenancy;

/// <summary>
/// F1.2-BR3: background work reached for tenant data without naming its tenant. Thrown before any tenant data is read
/// or saved, so the job fails with this error and touches no data (F1.2-AC3). Never expected in normal operation: it
/// means a job lost or never had its tenant, and running it again will not help.
/// </summary>
public sealed class MissingTenantContextException : InvalidOperationException
{
    public MissingTenantContextException()
        : this("A background job cannot run without a tenant context.")
    {
    }

    public MissingTenantContextException(string message)
        : base(message)
    {
    }

    public MissingTenantContextException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
