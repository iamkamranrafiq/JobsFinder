namespace JobsFinder.Application.Notifications;

/// <summary>
/// Email, in-app and SignalR events (spec 3.9). Implemented in an outer project (e.g. CompositeNotificationService);
/// tests use fakes.
/// </summary>
public interface INotificationService
{
    Task PublishAsync(AgentNotification notification, CancellationToken cancellationToken);
}

public enum AgentNotificationKind
{
    /// <summary>A cycle finished; <see cref="AgentNotification.Count"/> is the number of applications it recorded.</summary>
    CycleCompleted,

    /// <summary>Applications need the user; <see cref="AgentNotification.Count"/> is how many.</summary>
    NeedsYou,
}

/// <summary>Ids and counts only: notifications never carry CV content or other personal data.</summary>
public sealed record AgentNotification(Guid TenantId, Guid CycleId, AgentNotificationKind Kind, int Count);
