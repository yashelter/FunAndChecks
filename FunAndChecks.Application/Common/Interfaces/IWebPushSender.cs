namespace FunAndChecks.Application.Common.Interfaces;

public enum WebPushSendResult
{
    Sent = 0,
    Expired = 1,
    Failed = 2,
}

public interface IWebPushSender
{
    bool IsEnabled { get; }
    string? PublicKey { get; }
    Task<WebPushSendResult> SendAsync(string endpoint, string p256dh, string auth, string payloadJson, CancellationToken ct = default);
}
