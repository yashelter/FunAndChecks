using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Notifications;

public class NotificationService(
    IApplicationDbContext db,
    IUserNotifier notifier,
    ILogger<NotificationService> logger,
    IPushSubscriptionService? push = null,
    NotificationDeliveryQueue? delivery = null)
    : INotificationService
{
    /// <summary>Уведомления не копятся бесконечно: храним последние на пользователя.</summary>
    public const int KeepPerUser = 200;

    private sealed record Counts(int Total, int Unread);

    public async Task NotifyAsync(IEnumerable<Guid> userIds, NotificationRequest request, CancellationToken ct = default)
    {
        var recipients = userIds.Distinct().ToList();
        if (recipients.Count == 0) return;
        try
        {
            List<Guid> existing = await db.Students.Select(s => s.Id).Where(id => recipients.Contains(id))
                .Union(db.Admins.Select(a => a.Id).Where(id => recipients.Contains(id))).ToListAsync(ct);
            await SendAsync(existing, request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to store {Type} notifications for {Count} users.", request.Type, recipients.Count);
        }
    }

    public async Task SendAsync(IReadOnlyCollection<Guid> recipients, NotificationRequest request, CancellationToken ct = default)
    {
        if (recipients.Count == 0)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        List<Notification> created = recipients.Distinct().Select(userId => new Notification
        {
            UserId = userId,
            Type = request.Type,
            Subject = Truncate(request.Subject, 300)!,
            ActorName = Truncate(request.ActorName, 201),
            Link = Truncate(request.Link, 300),
            CreatedAtUtc = now
        }).ToList();
        db.Notifications.AddRange(created);
        await db.SaveChangesAsync(ct);

        if (delivery is not null)
        {
            delivery.Enqueue(created);
            return;
        }
        await DeliverAsync(created, ct);
    }

    public async Task DeliverAsync(IReadOnlyCollection<Notification> created, CancellationToken ct)
    {
        foreach (Notification notification in created)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await notifier.NotificationCreatedAsync(notification.UserId, ToDto(notification), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Notification {Id} was stored, but realtime delivery failed.", notification.Id);
            }
        }

        if (push is not null && !ct.IsCancellationRequested)
        {
            try
            {
                await push.SendToUsersAsync(created, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Notifications were stored, but Web Push delivery failed.");
            }
        }
    }

    public async Task<NotificationPageDto> ListAsync(Guid userId, int page, int pageSize, CancellationToken ct = default)
    {
        ProfileValidation.Page(page, pageSize);
        if (page == 1) await TrimAsync(db, userId, ct);
        var mine = db.Notifications.AsNoTracking().Where(n => n.UserId == userId);
        Counts? counts = await mine.GroupBy(n => n.UserId)
            .Select(g => new Counts(g.Count(), g.Count(n => n.ReadAtUtc == null)))
            .SingleOrDefaultAsync(ct);
        int total = counts?.Total ?? 0;
        int unread = counts?.Unread ?? 0;
        var items = await mine.OrderByDescending(n => n.CreatedAtUtc).ThenByDescending(n => n.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new(items.Select(ToDto).ToList(), total, unread, page, pageSize);
    }

    public async Task MarkReadAsync(Guid userId, long id, CancellationToken ct = default)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId, ct)
            ?? throw new NotFoundException("Notification not found.", "notification.not_found");
        notification.ReadAtUtc ??= DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkAllReadAsync(Guid userId, CancellationToken ct = default)
    {
        var unread = await db.Notifications.Where(n => n.UserId == userId && n.ReadAtUtc == null).ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var notification in unread) notification.ReadAtUtc = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid userId, long id, CancellationToken ct = default)
    {
        var notification = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id && n.UserId == userId, ct)
            ?? throw new NotFoundException("Notification not found.", "notification.not_found");
        // Непрочитанное сначала открывают или отмечают прочитанным — иначе его легко смахнуть не глядя.
        if (notification.ReadAtUtc is null)
            throw new ConflictException("Only read notifications can be removed.", "notification.unread");
        db.Notifications.Remove(notification);
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> DeleteReadAsync(Guid userId, CancellationToken ct = default)
    {
        var read = await db.Notifications.Where(n => n.UserId == userId && n.ReadAtUtc != null).ToListAsync(ct);
        db.Notifications.RemoveRange(read);
        await db.SaveChangesAsync(ct);
        return read.Count;
    }

    /// <summary>
    /// Оставляет пользователю последние <see cref="KeepPerUser"/> уведомлений одним DELETE, без загрузки строк.
    /// Вызывается при чтении и фоновой очисткой — для тех, кто приложение не открывает.
    /// </summary>
    public static async Task<int> TrimAsync(IApplicationDbContext db, Guid userId, CancellationToken ct)
    {
        var boundary = await db.Notifications.Where(n => n.UserId == userId)
            .OrderByDescending(n => n.CreatedAtUtc).ThenByDescending(n => n.Id).Skip(KeepPerUser - 1)
            .Select(n => new { n.CreatedAtUtc, n.Id })
            .FirstOrDefaultAsync(ct);
        if (boundary is null) return 0;
        return await db.Notifications
            .Where(n => n.UserId == userId && (n.CreatedAtUtc < boundary.CreatedAtUtc
                                               || (n.CreatedAtUtc == boundary.CreatedAtUtc && n.Id < boundary.Id)))
            .ExecuteDeleteAsync(ct);
    }

    internal static NotificationDto ToDto(Notification n) =>
        new(n.Id, n.Type, n.Subject, n.ActorName, n.Link, n.CreatedAtUtc, n.ReadAtUtc.HasValue);

    private static string? Truncate(string? value, int length) =>
        value is null || value.Length <= length ? value : value[..length];
}
