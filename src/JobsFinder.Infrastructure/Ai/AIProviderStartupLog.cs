using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Infrastructure.Ai;

/// <summary>
/// Logs once at startup which AI provider and model are configured (JF-179), so a retired model is easy to spot.
/// Never logs an API key.
/// </summary>
internal sealed partial class AIProviderStartupLog(AIOptions options, ILogger<AIProviderStartupLog> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var provider = options.ResolveProvider();
        var model = ModelOf(options, provider);
        LogConfigured(logger, provider, model);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static string ModelOf(AIOptions options, AIProviderKind provider) => provider switch
    {
        AIProviderKind.Anthropic => options.Anthropic.Model,
        AIProviderKind.Gemini => options.Gemini.Model,
        AIProviderKind.OpenAI => options.OpenAI.Model,
        _ => "none",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "AI provider {Provider} configured with model {Model}")]
    private static partial void LogConfigured(ILogger logger, AIProviderKind provider, string model);
}
