using System.Net;
using FunAndChecks.Application.Common.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WebPush;

namespace FunAndChecks.Infrastructure.Notifications;

public sealed class WebPushSender(IOptions<WebPushOptions> options, ILogger<WebPushSender> logger)
    : IWebPushSender, IDisposable
{
    private readonly HttpClient _httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    });
    private readonly WebPushOptions _options = options.Value;

    public bool IsEnabled => _options.IsConfigured;
    public string? PublicKey => IsEnabled ? _options.PublicKey.Trim() : null;

    public async Task<WebPushSendResult> SendAsync(string endpoint, string p256dh, string auth, string payloadJson,
        CancellationToken ct = default)
    {
        if (!IsEnabled)
            return WebPushSendResult.Failed;

        try
        {
            using var client = new WebPushClient(_httpClient);
            var subscription = new global::WebPush.PushSubscription(endpoint, p256dh, auth);
            var vapid = new VapidDetails(_options.Subject.Trim(), _options.PublicKey.Trim(), _options.PrivateKey.Trim());
            await client.SendNotificationAsync(subscription, payloadJson, vapid, ct);
            return WebPushSendResult.Sent;
        }
        catch (WebPushException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            logger.LogDebug(ex, "Web Push subscription expired with status {StatusCode}.", (int)ex.StatusCode);
            return WebPushSendResult.Expired;
        }
        catch (WebPushException ex)
        {
            logger.LogWarning(ex, "Web Push delivery failed with status {StatusCode}.", (int)ex.StatusCode);
            return WebPushSendResult.Failed;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Web Push delivery failed unexpectedly.");
            return WebPushSendResult.Failed;
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
