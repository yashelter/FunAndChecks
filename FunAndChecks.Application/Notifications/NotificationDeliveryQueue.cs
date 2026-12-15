using System.Threading.Channels;
using FunAndChecks.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Notifications;

public sealed class NotificationDeliveryQueue(ILogger<NotificationDeliveryQueue> logger)
{
    private const int BATCH_SIZE = 64;
    private const int MAX_BATCHES = 128;
    private readonly Channel<Notification[]> _channel = Channel.CreateBounded<Notification[]>(MAX_BATCHES);

    public void Enqueue(IReadOnlyCollection<Notification> notifications)
    {
        foreach (Notification[] batch in notifications.Chunk(BATCH_SIZE))
        {
            if (!_channel.Writer.TryWrite(batch))
            {
                logger.LogWarning("Delivery queue full. {Count} notifications remain available in the inbox.", batch.Length);
            }
        }
    }

    public IAsyncEnumerable<IReadOnlyCollection<Notification>> ReadAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}
