using JobsFinder.Application.Abstractions;
using JobsFinder.Application.Applying;
using JobsFinder.Application.BackgroundJobs;
using JobsFinder.Application.Cv;
using JobsFinder.Application.Cycles;
using JobsFinder.Application.Jobs;
using JobsFinder.Application.Sourcing;
using JobsFinder.Application.Tenancy;
using JobsFinder.Infrastructure.Ai;
using JobsFinder.Infrastructure.Cv;
using JobsFinder.Infrastructure.Persistence;
using JobsFinder.Infrastructure.Persistence.Repositories;
using JobsFinder.Infrastructure.Sourcing;
using JobsFinder.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobsFinder.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("JobsFinder")
            ?? throw new InvalidOperationException("Connection string 'JobsFinder' is missing.");

        // F1.2: a host with signed-in users (the API) registers its own tenant context first. Every other host starts each
        // scope with no tenant (no tenant data visible or saved) and names the tenant explicitly for each job.
        services.TryAddScoped<ExplicitTenantContext>();
        services.TryAddScoped<ITenantScope>(sp => sp.GetRequiredService<ExplicitTenantContext>());
        services.TryAddScoped<ITenantContext>(sp => sp.GetRequiredService<ExplicitTenantContext>());

        // No lazy loading proxies: load related data explicitly with Include or projections.
        services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<IJobRepository, JobRepository>();
        services.AddScoped<ICvRepository, CvRepository>();
        services.AddScoped<IJobPostingRepository, JobPostingRepository>();
        services.AddScoped<IFetchRunRepository, FetchRunRepository>();
        services.AddScoped<IApplyRunRepository, ApplyRunRepository>();
        services.AddScoped<ICycleRepository, CycleRepository>();

        // F1.3: the durable job queue, and how a worker tells a database outage from an error in the work.
        services.AddScoped<IBackgroundJobRepository, BackgroundJobRepository>();
        services.AddSingleton<ITransientFailureDetector, NpgsqlTransientFailureDetector>();
        services.AddSingleton<ICvTextExtractor, CvTextExtractor>();

        services.AddAIProvider(configuration);
        services.AddJobSource(configuration);

        return services;
    }

    private static void AddJobSource(this IServiceCollection services, IConfiguration configuration)
    {
        // A missing token or actor must not stop the app: the fetch itself fails as "Source unavailable" (F0.2-AC4).
        var options = configuration.GetSection(ApifyOptions.SectionName).Get<ApifyOptions>() ?? new ApifyOptions();
        services.AddSingleton(options);

        services.AddHttpClient<IJobSource, ApifyJobSource>(client =>
            {
                client.BaseAddress = options.BaseUrl;
                client.Timeout = TimeSpan.FromSeconds(60);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false });

        // F0.2-AC1: one instance is both the runner the handlers see and the hosted service that runs the fetch.
        services.AddSingleton<FetchWorker>();
        services.AddSingleton<IFetchRunner>(sp => sp.GetRequiredService<FetchWorker>());
        services.AddHostedService(sp => sp.GetRequiredService<FetchWorker>());
    }

    private static void AddAIProvider(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(AIOptions.SectionName).Get<AIOptions>() ?? new AIOptions();
        services.AddSingleton(options);
        services.AddHostedService<AIProviderStartupLog>();

        switch (options.ResolveProvider())
        {
            case AIProviderKind.Anthropic:
                if (string.IsNullOrWhiteSpace(options.Anthropic.ApiKey))
                {
                    throw new InvalidOperationException(
                        "AI:Provider is 'Anthropic' but AI:Anthropic:ApiKey is not set. Set it with user-secrets or an environment variable.");
                }

                services.AddHttpClient<IAIProvider, AnthropicAIProvider>(client =>
                {
                    client.BaseAddress = options.Anthropic.BaseUrl;
                    client.Timeout = TimeSpan.FromSeconds(options.Anthropic.TimeoutSeconds);
                });
                break;

            case AIProviderKind.Gemini:
                // JF-175-AC2: a missing key does not stop startup; each call fails as "unavailable" instead.
                // Egress: the adapter may only reach the Gemini API host, and never follows redirects.
                if (!options.Gemini.IsAllowedEndpoint())
                {
                    throw new InvalidOperationException(
                        $"AI:Gemini:BaseUrl must be https://{GeminiOptions.AllowedHost}/.");
                }

                services.AddProviderHttpClient<GeminiAIProvider>(options.Gemini.BaseUrl, options.Gemini.TimeoutSeconds);
                break;

            case AIProviderKind.OpenAI:
                // JF-176-AC2: a missing key does not stop startup; each call fails as "unavailable" instead.
                // Egress: the adapter may only reach the OpenAI API host, and never follows redirects.
                if (!options.OpenAI.IsAllowedEndpoint())
                {
                    throw new InvalidOperationException(
                        $"AI:OpenAI:BaseUrl must be https://{OpenAIOptions.AllowedHost}/.");
                }

                services.AddProviderHttpClient<OpenAIAIProvider>(options.OpenAI.BaseUrl, options.OpenAI.TimeoutSeconds);
                break;

            default:
                services.AddSingleton<IAIProvider, StubAIProvider>();
                break;
        }
    }

    /// <summary>A typed AI client that keeps no cookies and never follows a redirect off the allowed host.</summary>
    private static void AddProviderHttpClient<TProvider>(this IServiceCollection services, Uri baseUrl, int timeoutSeconds)
        where TProvider : class, IAIProvider =>
        services.AddHttpClient<IAIProvider, TProvider>(client =>
            {
                client.BaseAddress = baseUrl;
                client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
            });
}
