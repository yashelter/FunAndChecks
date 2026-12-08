namespace FunAndChecks.Infrastructure.Notifications;

/// <summary>
/// Настройки Web Push (VAPID). Секция "WebPush".
/// Если параметры не заданы, Web Push отключён и отправка безопасно пропускается.
/// </summary>
public class WebPushOptions
{
    public const string SectionName = "WebPush";

    public string Subject { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string PrivateKey { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Subject) &&
        !string.IsNullOrWhiteSpace(PublicKey) &&
        !string.IsNullOrWhiteSpace(PrivateKey);
}
