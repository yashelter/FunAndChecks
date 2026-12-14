using System.Text.Json;
using FluentValidation;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace FunAndChecks.Application.Notifications;

public class PushSubscriptionService(
    IApplicationDbContext db,
    IWebPushSender pushSender,
    ILogger<PushSubscriptionService> logger) : IPushSubscriptionService
{
    private static readonly PushSubscribeRequestValidator SubscribeValidator = new();
    private static readonly JsonSerializerOptions PayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public PushConfigDto GetConfig() =>
        new(pushSender.IsEnabled, pushSender.IsEnabled ? pushSender.PublicKey : null);

    public async Task SubscribeAsync(Guid userId, PushSubscribeRequest request, string? userAgent, CancellationToken ct = default)
    {
        await SubscribeValidator.ValidateAndThrowAsync(request, ct);

        var endpoint = request.Endpoint.Trim();
        var p256dh = request.P256dh.Trim();
        var auth = request.Auth.Trim();
        var trimmedUserAgent = Truncate(string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim(), 512);
        var now = DateTime.UtcNow;

        var existing = await db.PushSubscriptions.SingleOrDefaultAsync(s => s.Endpoint == endpoint, ct);
        if (existing is not null)
        {
            // Один и тот же браузерный endpoint на общем устройстве может сменить аккаунт.
            existing.UserId = userId;
            existing.P256dh = p256dh;
            existing.Auth = auth;
            existing.UserAgent = trimmedUserAgent;
            existing.LastUsedAtUtc = now;
        }
        else
        {
            db.PushSubscriptions.Add(new PushSubscription
            {
                UserId = userId,
                Endpoint = endpoint,
                P256dh = p256dh,
                Auth = auth,
                UserAgent = trimmedUserAgent,
                CreatedAtUtc = now,
                LastUsedAtUtc = now,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task UnsubscribeAsync(Guid userId, string endpoint, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return;

        var normalized = endpoint.Trim();
        var existing = await db.PushSubscriptions
            .SingleOrDefaultAsync(s => s.UserId == userId && s.Endpoint == normalized, ct);
        if (existing is null)
            return;

        db.PushSubscriptions.Remove(existing);
        await db.SaveChangesAsync(ct);
    }

    public async Task SendToUsersAsync(IReadOnlyCollection<Notification> notifications, CancellationToken ct = default)
    {
        if (notifications.Count == 0 || !pushSender.IsEnabled)
            return;

        try
        {
            var userIds = notifications.Select(n => n.UserId).Distinct().ToList();
            var subscriptions = await db.PushSubscriptions
                .Where(s => userIds.Contains(s.UserId))
                .ToListAsync(ct);
            if (subscriptions.Count == 0)
                return;

            var adminIds = (await db.Admins.AsNoTracking()
                .Where(a => userIds.Contains(a.Id))
                .Select(a => a.Id)
                .ToListAsync(ct))
                .ToHashSet();

            var subsByUser = subscriptions.ToLookup(s => s.UserId);
            var expired = new HashSet<PushSubscription>();
            var touched = false;
            var now = DateTime.UtcNow;

            foreach (var notification in notifications)
            {
                if (!subsByUser.Contains(notification.UserId))
                    continue;

                var userSubs = subsByUser[notification.UserId];
                var payload = BuildPayload(notification, adminIds.Contains(notification.UserId));
                var payloadJson = JsonSerializer.Serialize(payload, PayloadJsonOptions);

                foreach (var sub in userSubs)
                {
                    if (expired.Contains(sub) || ct.IsCancellationRequested)
                        continue;

                    WebPushSendResult result;
                    try
                    {
                        result = await pushSender.SendAsync(sub.Endpoint, sub.P256dh, sub.Auth, payloadJson, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Web Push send threw unexpectedly for subscription {SubscriptionId}.", sub.Id);
                        continue;
                    }

                    if (result == WebPushSendResult.Expired)
                    {
                        expired.Add(sub);
                    }
                    else if (result == WebPushSendResult.Sent)
                    {
                        sub.LastUsedAtUtc = now;
                        touched = true;
                    }
                }
            }

            if (expired.Count > 0)
                db.PushSubscriptions.RemoveRange(expired);

            if (expired.Count > 0 || touched)
                await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to dispatch Web Push notifications.");
        }
    }

    private static PushPayload BuildPayload(Notification notification, bool isAdmin)
    {
        var (title, body) = FormatText(notification);
        var basePath = isAdmin ? "/admin" : "/student";
        var url = notification.Link is { Length: > 0 } link
            ? $"{basePath}/{link.TrimStart('/')}"
            : basePath;
        var tag = $"fc-{notification.Type}-{notification.Id}";
        return new PushPayload(title, body, url, tag);
    }

    private static (string Title, string Body) FormatText(Notification n)
    {
        var subject = Truncate(n.Subject, 160) ?? string.Empty;
        var body = n.Type switch
        {
            NotificationType.AchievementGranted => $"Вам выдано достижение «{subject}»",
            NotificationType.ForumReply => PrefixActor(n.ActorName, $"Новый ответ в «{subject}»"),
            NotificationType.ForumMention => PrefixActor(n.ActorName, $"Вас упомянули в «{subject}»"),
            NotificationType.ForumAnnouncement => PrefixActor(n.ActorName, subject),
            NotificationType.SurveyAvailable => $"Доступен опрос «{subject}»",
            NotificationType.VariantAssigned => $"Преподаватель выдал вам вариант — {subject}",
            NotificationType.DirectMessage => $"Новое личное сообщение от {subject}",
            NotificationType.SlotCalled => PrefixActor(n.ActorName, $"Вас вызвали на сдачу — {subject}"),
            _ => subject,
        };

        var title = n.Type switch
        {
            NotificationType.AchievementGranted => "Новое достижение",
            NotificationType.ForumReply => "Новый ответ",
            NotificationType.ForumMention => "Упоминание",
            NotificationType.ForumAnnouncement => "Объявление",
            NotificationType.SurveyAvailable => "Новый опрос",
            NotificationType.VariantAssigned => "Выдан вариант",
            NotificationType.DirectMessage => "Личное сообщение",
            NotificationType.SlotCalled => "Вас вызвали!",
            _ => "FunAndChecks",
        };

        return (title, Truncate(body, 240) ?? title);
    }

    private static string PrefixActor(string? actor, string message) =>
        string.IsNullOrWhiteSpace(actor) ? message : $"{actor}: {message}";

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];

    private sealed record PushPayload(string Title, string Body, string Url, string Tag);
}
