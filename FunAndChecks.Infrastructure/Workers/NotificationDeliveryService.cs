using FunAndChecks.Application.Backups;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Infrastructure.Workers;

public sealed class NotificationDeliveryService(
    NotificationDeliveryQueue queue,
    IServiceScopeFactory scopes,
    MaintenanceModeState maintenance,
    ILogger<NotificationDeliveryService> logger) : BackgroundService
{
    private const int MAX_WORKERS = 4;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(queue.ReadAsync(stoppingToken),
            new ParallelOptions { MaxDegreeOfParallelism = MAX_WORKERS, CancellationToken = stoppingToken },
            DeliverAsync);

    private async ValueTask DeliverAsync(IReadOnlyCollection<Notification> batch, CancellationToken cancellationToken)
    {
        maintenance.RequestStarted();
        try
        {
            if (maintenance.IsActive)
            {
                return;
            }
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            NotificationService service = scope.ServiceProvider.GetRequiredService<NotificationService>();
            await service.DeliverAsync(batch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Background delivery failed for {Count} stored notifications.", batch.Count);
        }
        finally
        {
            maintenance.RequestFinished();
        }
    }
}
