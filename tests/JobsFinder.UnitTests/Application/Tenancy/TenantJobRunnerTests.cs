using JobsFinder.Application.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.UnitTests.Application.Tenancy;

/// <summary>
/// F1.2-AC3 / BR3: a background job runs only inside an explicit tenant context. Without a tenant it fails before any
/// scope exists, so it cannot touch data; with one, the tenant is named in a fresh scope before the job's code runs.
/// </summary>
public sealed class TenantJobRunnerTests
{
    public static TheoryData<Guid?> MissingTenants => new() { null, Guid.Empty };

    [Theory]
    [MemberData(nameof(MissingTenants))]
    [Trait("REQ", "F1.2-AC3")]
    public async Task RunAsync_NoTenant_ThrowsBeforeAnyScopeAndNeverRunsTheJob_F1_2_AC3(Guid? tenantId)
    {
        using var host = new Harness();
        var ran = false;

        await Assert.ThrowsAsync<MissingTenantContextException>(() => host.Runner.RunAsync(
            tenantId,
            (_, _) =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            CancellationToken.None));

        Assert.False(ran);
        Assert.Equal(0, host.Scopes.Created);
    }

    [Theory]
    [MemberData(nameof(MissingTenants))]
    [Trait("REQ", "F1.2-AC3")]
    public async Task RunAsyncOfT_NoTenant_ThrowsAndNeverRunsTheJob_F1_2_AC3(Guid? tenantId)
    {
        using var host = new Harness();
        var ran = false;

        await Assert.ThrowsAsync<MissingTenantContextException>(() => host.Runner.RunAsync(
            tenantId,
            (_, _) =>
            {
                ran = true;
                return Task.FromResult(1);
            },
            CancellationToken.None));

        Assert.False(ran);
        Assert.Equal(0, host.Scopes.Created);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task RunAsync_HostContextIgnoresTheScope_ThrowsAndNeverRunsTheJob_F1_2_BR3()
    {
        // A host whose tenant context does not follow ITenantScope (the API's, outside a request) would run the job for
        // no tenant at all.
        using var host = new Harness(followsScope: false);
        var ran = false;

        await Assert.ThrowsAsync<MissingTenantContextException>(() => host.Runner.RunAsync(
            Guid.CreateVersion7(),
            (_, _) =>
            {
                ran = true;
                return Task.CompletedTask;
            },
            CancellationToken.None));

        Assert.False(ran);
        Assert.Equal(1, host.Scopes.Created);
        Assert.All(host.Scopes.Contexts, c => Assert.True(c.Disposed));
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task RunAsync_WithTenant_NamesTheTenantBeforeTheJobRuns_F1_2_BR3()
    {
        using var host = new Harness();
        var tenant = Guid.CreateVersion7();
        using var stop = new CancellationTokenSource();
        FakeTenantContext? context = null;
        Guid[] namedBeforeJob = [];
        Guid? seen = null;
        CancellationToken given = default;

        var result = await host.Runner.RunAsync(
            tenant,
            (services, ct) =>
            {
                context = services.GetRequiredService<FakeTenantContext>();
                namedBeforeJob = [.. context.Uses];
                seen = services.GetRequiredService<ITenantContext>().TenantId;
                given = ct;
                return Task.FromResult(42);
            },
            stop.Token);

        Assert.Equal(42, result);
        Assert.Equal([tenant], namedBeforeJob);
        Assert.Equal(tenant, seen);
        Assert.Equal(stop.Token, given);
        Assert.True(context!.Disposed);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task RunAsync_TwoJobs_EachRunsInAFreshScopeForItsOwnTenant_F1_2_BR3()
    {
        using var host = new Harness();
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();

        var aContext = await host.Runner.RunAsync(a, (s, _) => Task.FromResult(s.GetRequiredService<FakeTenantContext>()), CancellationToken.None);
        var bContext = await host.Runner.RunAsync(b, (s, _) => Task.FromResult(s.GetRequiredService<FakeTenantContext>()), CancellationToken.None);

        Assert.NotSame(aContext, bContext);
        Assert.Equal([a], aContext.Uses);
        Assert.Equal([b], bContext.Uses);
        Assert.Equal(2, host.Scopes.Created);
    }

    [Fact]
    [Trait("REQ", "F1.2-BR3")]
    public async Task RunAsync_JobFails_ErrorReachesTheWorkerAndTheScopeIsDisposed_F1_2_BR3()
    {
        using var host = new Harness();
        FakeTenantContext? context = null;

        var error = await Assert.ThrowsAsync<TimeoutException>(() => host.Runner.RunAsync(
            Guid.CreateVersion7(),
            (services, _) =>
            {
                context = services.GetRequiredService<FakeTenantContext>();
                throw new TimeoutException("job failed");
            },
            CancellationToken.None));

        Assert.Equal("job failed", error.Message);
        Assert.True(context!.Disposed);
    }

    /// <summary>A background host's container with the fake tenant context, and the runner over it.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider _provider;

        public Harness(bool followsScope = true)
        {
            var services = new ServiceCollection();
            services.AddScoped(_ => new FakeTenantContext(followsScope));
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<FakeTenantContext>());
            services.AddScoped<ITenantScope>(sp => sp.GetRequiredService<FakeTenantContext>());
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            Scopes = new CountingScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>());
            Runner = new TenantJobRunner(Scopes);
        }

        public CountingScopeFactory Scopes { get; }

        public TenantJobRunner Runner { get; }

        public void Dispose() => _provider.Dispose();
    }

    /// <summary>
    /// The tenant context of a fake background host. With <c>followsScope: false</c> it ignores <see cref="Use"/>, like a
    /// host whose context only knows signed-in users.
    /// </summary>
    private sealed class FakeTenantContext(bool followsScope) : ITenantContext, ITenantScope, IDisposable
    {
        private Guid? _named;

        public List<Guid> Uses { get; } = [];

        public bool Disposed { get; private set; }

        public Guid? TenantId => followsScope ? _named : null;

        public void Use(Guid tenantId)
        {
            Uses.Add(tenantId);
            _named = tenantId;
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>Counts the scopes created and keeps each one's tenant context.</summary>
    private sealed class CountingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        public int Created { get; private set; }

        public List<FakeTenantContext> Contexts { get; } = [];

        public IServiceScope CreateScope()
        {
            Created++;
            var scope = inner.CreateScope();
            Contexts.Add(scope.ServiceProvider.GetRequiredService<FakeTenantContext>());
            return scope;
        }
    }
}
