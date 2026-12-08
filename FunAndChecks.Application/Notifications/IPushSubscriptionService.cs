using FunAndChecks.Domain.Entities;

namespace FunAndChecks.Application.Notifications;

public interface IPushSubscriptionService
{
    PushConfigDto GetConfig();
    Task SubscribeAsync(Guid userId, PushSubscribeRequest request, string? userAgent, CancellationToken ct = default);
    Task UnsubscribeAsync(Guid userId, string endpoint, CancellationToken ct = default);
    Task SendToUsersAsync(IReadOnlyCollection<Notification> notifications, CancellationToken ct = default);
}
