using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JobsFinder.Infrastructure.Identity;

/// <summary>Warns once at startup when Development runs with a random signing key. Never logs the key.</summary>
internal sealed partial class JwtKeyStartupLog(JwtSettings settings, ILogger<JwtKeyStartupLog> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (settings.IsEphemeralKey)
        {
            LogEphemeralKey(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Auth:Jwt:SigningKey is not set; using a random key for this process. Sign-ins end when the API restarts.")]
    private static partial void LogEphemeralKey(ILogger logger);
}
