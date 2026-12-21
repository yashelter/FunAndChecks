using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace Frontend.Shared.Services;

/// <summary>
/// Подставляет Bearer-токен в запросы к API. Если access-токен истёк (или вот-вот истечёт),
/// заранее обновляет его по refresh-токену — бесшовно для пользователя.
/// Если GET/HEAD-запрос всё же получил 401 (например, из-за сбитых часов телефона или пробуждения PWA),
/// один раз обновляет токен и повторяет запрос.
/// </summary>
public class AuthHeaderHandler(TokenStore tokenStore, TokenRefresher refresher) : DelegatingHandler
{
    private static readonly TimeSpan ExpiryLeeway = TimeSpan.FromSeconds(30);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await tokenStore.GetTokenAsync();

        // Запросы к самому auth-эндпоинту и публичным иммутабельным медиа достижений не требуют Bearer-токена.
        var path = request.RequestUri?.AbsolutePath;
        var isAuthRequest = path?.Contains("/api/auth/", StringComparison.OrdinalIgnoreCase) == true;
        var isPublicMedia = path?.Contains("/api/achievements/media/", StringComparison.OrdinalIgnoreCase) == true;
        bool attemptedRefresh = false;

        if (!isAuthRequest && !isPublicMedia && !string.IsNullOrEmpty(token) && IsExpiredOrSoon(token))
        {
            attemptedRefresh = true;
            string? refreshed = await refresher.RefreshAsync().WaitAsync(cancellationToken);
            if (!string.IsNullOrEmpty(refreshed))
            {
                token = refreshed;
            }
        }

        ApplyHeaders(request, isPublicMedia ? null : token);

        var response = await base.SendAsync(request, cancellationToken);
        if (!isAuthRequest && !isPublicMedia && !attemptedRefresh &&
            response.StatusCode == HttpStatusCode.Unauthorized &&
            !string.IsNullOrEmpty(token) &&
            IsSafeToRetry(request))
        {
            string? refreshed = await refresher.RefreshAsync().WaitAsync(cancellationToken);
            if (!string.IsNullOrEmpty(refreshed))
            {
                response.Dispose();
                using var retry = CloneRequestWithoutBody(request);
                ApplyHeaders(retry, refreshed);
                return await base.SendAsync(retry, cancellationToken);
            }
        }

        return response;
    }

    private static void ApplyHeaders(HttpRequestMessage request, string? token)
    {
        if (!string.IsNullOrEmpty(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Культуру берём из процесса, а не из CultureService: HttpClientFactory строит
        // обработчики в собственном DI-scope, где scoped-сервис был бы пустым инстансом.
        request.Headers.AcceptLanguage.Clear();
        request.Headers.AcceptLanguage.ParseAdd(CurrentCultureName());
    }

    private static bool IsSafeToRetry(HttpRequestMessage request) =>
        request.Content is null && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);

    private static HttpRequestMessage CloneRequestWithoutBody(HttpRequestMessage original)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri) { Version = original.Version };
        foreach (var header in original.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return clone;
    }

    private static string CurrentCultureName() =>
        CultureInfo.CurrentUICulture.Name is "en-US" or "ru-RU" ? CultureInfo.CurrentUICulture.Name : "en-US";

    internal static bool IsExpiredOrSoon(string token) =>
        JwtPayloadParser.TryParse(token, out var jwt) && jwt!.ValidTo <= DateTime.UtcNow + ExpiryLeeway;
}
