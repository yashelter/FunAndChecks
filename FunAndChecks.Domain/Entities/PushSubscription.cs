namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Подписка браузера пользователя на Web Push уведомления.
/// </summary>
public class PushSubscription
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public required string Endpoint { get; set; }
    public required string P256dh { get; set; }
    public required string Auth { get; set; }
    public string? UserAgent { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime LastUsedAtUtc { get; set; }
}
