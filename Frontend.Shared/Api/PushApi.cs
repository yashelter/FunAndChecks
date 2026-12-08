using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

public sealed record PushConfigDto(bool Enabled, string? PublicKey);

public sealed record PushSubscribeRequest(string Endpoint, string P256dh, string Auth);

public sealed record PushUnsubscribeRequest(string Endpoint);

/// <summary>Эндпоинты Web Push подписок текущего пользователя — /api/me/push.</summary>
public class PushApi(HttpClient http, IStringLocalizer<AppStrings> loc) : ApiClientBase(http, loc)
{
    public Task<PushConfigDto> GetConfigAsync(CancellationToken ct = default) =>
        GetAsync<PushConfigDto>("api/me/push/config", ct);

    public Task SubscribeAsync(PushSubscribeRequest request, CancellationToken ct = default) =>
        PostAsync("api/me/push/subscribe", request, ct);

    public Task UnsubscribeAsync(PushUnsubscribeRequest request, CancellationToken ct = default) =>
        PostAsync("api/me/push/unsubscribe", request, ct);
}
