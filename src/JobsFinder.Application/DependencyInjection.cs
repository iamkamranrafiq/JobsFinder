using FluentValidation;
using JobsFinder.Application.Agent;
using JobsFinder.Application.Applying;
using JobsFinder.Application.Auth;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Jobs;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tenancy;
using Microsoft.Extensions.DependencyInjection;

namespace JobsFinder.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddValidatorsFromAssembly(typeof(DependencyInjection).Assembly, includeInternalTypes: true);

        // F1.2-BR3: background workers run every job on tenant data through this guard.
        services.AddSingleton<TenantJobRunner>();

        // One handler class per use case; register new ones here.
        services.AddScoped<CreateJobHandler>();
        services.AddScoped<GetJobHandler>();
        services.AddScoped<SearchJobsHandler>();

        services.AddSingleton(new CvParsingSettings());
        services.AddScoped<UploadCvHandler>();
        services.AddScoped<GetCvHandler>();
        services.AddScoped<DownloadCvFileHandler>();
        services.AddScoped<SaveProfileVersionHandler>();
        services.AddScoped<GetActiveCvHandler>();

        services.AddScoped<FetchJobPostingsHandler>();
        services.AddScoped<StartFetchHandler>();
        services.AddScoped<GetSourceStatusHandler>();
        services.AddScoped<SearchPostingsHandler>();

        services.AddScoped<StartCycleHandler>();
        services.AddScoped<GetCycleHandler>();
        services.AddScoped<GetCycleScreenshotHandler>();

        return services;
    }

    /// <summary>
    /// Register, sign in, refresh, sign out and MFA (F1.1). Separate from <see cref="AddApplication"/> because they need
    /// an <see cref="IIdentityService"/>, an <see cref="IMfaService"/>, an <see cref="IAccessTokenIssuer"/>, an
    /// <see cref="IMfaChallengeTokens"/>, an <see cref="IAuthSessionRepository"/> and <see cref="AuthSessionSettings"/>,
    /// which only the API host registers.
    /// </summary>
    public static IServiceCollection AddAccountHandlers(this IServiceCollection services)
    {
        services.AddScoped<AuthSessionIssuer>();
        services.AddScoped<RegisterUserHandler>();
        services.AddScoped<LoginUserHandler>();
        services.AddScoped<RefreshSessionHandler>();
        services.AddScoped<LogoutUserHandler>();
        services.AddScoped<IsSessionActiveHandler>();
        services.AddScoped<VerifyMfaSignInHandler>();
        services.AddScoped<GetMfaStatusHandler>();
        services.AddScoped<BeginMfaSetupHandler>();
        services.AddScoped<EnableMfaHandler>();
        services.AddScoped<DisableMfaHandler>();

        return services;
    }

    /// <summary>
    /// The DryRun applier (F0.3). Separate from <see cref="AddApplication"/> because it needs an
    /// <see cref="IBrowserAutomationService"/>, which only a host with a browser registers; the API has none.
    /// </summary>
    public static IServiceCollection AddApplyPreparation(this IServiceCollection services)
    {
        services.AddSingleton(new ApplySettings());
        services.AddScoped<PrepareApplicationHandler>();
        services.AddScoped<RunCycleHandler>();

        return services;
    }

    /// <summary>
    /// The worker side of the durable job queue (F1.3). Separate from <see cref="AddApplication"/> because only a worker
    /// runs jobs; it runs cycle jobs, so it also needs <see cref="AddApplyPreparation"/>, and Infrastructure's queue and
    /// <see cref="Abstractions.ITransientFailureDetector"/>.
    /// </summary>
    public static IServiceCollection AddBackgroundJobProcessing(this IServiceCollection services)
    {
        services.AddSingleton<BackgroundJobProcessor>();

        return services;
    }

    /// <summary>
    /// The agent loop (F1.4-AC2). Separate from <see cref="AddApplication"/> because it needs an adapter for every
    /// provider port (<c>ICvProfileService</c>, <c>IMatchEngine</c>, <c>IContentGenerator</c>, <c>IApplicationChannel</c>,
    /// <c>IEntitlementService</c>, <c>IApplicationTracker</c>, <c>INotificationService</c>, <c>IJobSource</c>). Which
    /// adapters run is decided by the host's DI registrations and configuration only (F1.4-BR3); no host has them yet.
    /// </summary>
    public static IServiceCollection AddAgentLoop(this IServiceCollection services)
    {
        services.AddSingleton(new AgentLoopSettings());
        services.AddScoped<RunAgentCycleHandler>();

        return services;
    }
}
