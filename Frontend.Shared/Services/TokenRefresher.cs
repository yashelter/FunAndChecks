using System.Net.Http.Json;
using Frontend.Shared.Models;

namespace Frontend.Shared.Services;

/// <summary>
/// Обновляет access-токен по refresh-токену. Использует «сырой» HTTP-клиент (без AuthHeaderHandler),
/// чтобы не зациклить обновление. Одновременные вызовы делят одну операцию.
/// </summary>
public class TokenRefresher(IHttpClientFactory httpClientFactory, TokenStore tokenStore)
{
    private readonly object _lock = new();
    private Task<string?>? _inFlight;
    private DateTimeOffset _retryAfter;

    /// <summary>Возвращает новый access-токен или null (если refresh недействителен — токены очищаются).</summary>
    public Task<string?> RefreshAsync()
    {
        lock (_lock)
        {
            if (DateTimeOffset.UtcNow < _retryAfter)
            {
                return Task.FromResult<string?>(null);
            }
            _inFlight ??= DoRefreshAsync();
            return _inFlight;
        }
    }

    private static async Task<HttpResponseMessage> SendRefreshAsync(HttpClient client, RefreshRequest request,
        CancellationToken cancellationToken)
    {
        const string ENDPOINT = "api/auth/refresh";
        try
        {
            return await client.PostAsJsonAsync(ENDPOINT, request, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException)
        {
            return await client.PostAsJsonAsync(ENDPOINT, request, cancellationToken);
        }
    }

    private async Task<string?> DoRefreshAsync()
    {
        long version = tokenStore.Version;
        await Task.Yield();
        bool locked = false;
        try
        {
            bool shared = await tokenStore.IsSharedAsync();
            string? originalAccess = await tokenStore.GetTokenAsync();
            string? refreshToken = await tokenStore.GetRefreshTokenAsync();
            if (string.IsNullOrEmpty(refreshToken))
                return null;

            // Отдельный клиент без AuthHeaderHandler — иначе обновление зациклится.
            if (!shared)
            {
                locked = await tokenStore.AcquireRefreshAsync();
            }
            if (version != tokenStore.Version)
            {
                return null;
            }
            if (refreshToken != await tokenStore.GetRefreshTokenAsync())
            {
                return await ReadSiblingAccessAsync(originalAccess);
            }
            string? secret = await tokenStore.RetrySecretAsync(refreshToken);
            if (secret is null)
            {
                return null;
            }
            if (version != tokenStore.Version || refreshToken != await tokenStore.GetRefreshTokenAsync())
            {
                return null;
            }
            using HttpClient http = httpClientFactory.CreateClient("ApiRaw");
            using HttpResponseMessage response = await SendRefreshAsync(http, new RefreshRequest(refreshToken, secret), CancellationToken.None);

            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests &&
                    response.Headers.RetryAfter?.Delta is TimeSpan delay)
                {
                    lock (_lock)
                    {
                        _retryAfter = DateTimeOffset.UtcNow + delay;
                    }
                }
                // Временный отказ (лимит запросов, сбой или перезапуск сервера) не значит, что refresh недействителен:
                // токены сохраняем, следующая попытка обновит их. Выходим из сессии только на явный отказ.
                if (!IsRejection(response.StatusCode))
                    return null;
                return await TakeSiblingTokenOrClearAsync(version, refreshToken, shared, originalAccess);
            }

            AuthResponse? auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
            if (auth is null || string.IsNullOrEmpty(auth.AccessToken) || string.IsNullOrEmpty(auth.RefreshToken))
            {
                return null;
            }

            return await tokenStore.TryRotateAsync(version, refreshToken, shared, auth.AccessToken, auth.RefreshToken)
                ? auth.AccessToken : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (locked)
            {
                try { await tokenStore.ReleaseRefreshAsync(); }
                catch (Microsoft.JSInterop.JSException) { }
            }
            lock (_lock)
            {
                _inFlight = null;
            }
        }
    }

    /// <summary>
    /// Отказ при refresh может значить, что соседняя вкладка с тем же localStorage успела ротировать
    /// токен раньше нас. Тогда её пара уже (или вот-вот) в хранилище — берём её вместо выхода из системы.
    /// </summary>
    private async Task<string?> TakeSiblingTokenOrClearAsync(long version, string sentRefreshToken, bool shared, string? originalAccess)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var current = await tokenStore.GetRefreshTokenAsync();
            if (version != tokenStore.Version || string.IsNullOrEmpty(current))
                return null;
            if (current != sentRefreshToken)
                return await ReadSiblingAccessAsync(originalAccess);

            // Ответ проигравшему может прийти раньше, чем победитель запишет новую пару.
            if (attempt == 0)
                await Task.Delay(SiblingWriteGrace);
        }

        await tokenStore.TryRotateAsync(version, sentRefreshToken, shared, null, null);
        return null;
    }

    private async Task<string?> ReadSiblingAccessAsync(string? originalAccess)
    {
        string? current = await tokenStore.GetTokenAsync();
        if (originalAccess is null || current is null || originalAccess == current ||
            !JwtPayloadParser.TryParse(originalAccess, out JwtPayload? original) ||
            !JwtPayloadParser.TryParse(current, out JwtPayload? updated) || updated!.ValidTo <= DateTime.UtcNow)
        {
            return null;
        }
        string? owner = JwtAuthenticationStateProvider.CreateIdentity(original!.Claims)
            .FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        return owner is not null && JwtAuthenticationStateProvider.CreateIdentity(updated.Claims)
            .HasClaim(System.Security.Claims.ClaimTypes.NameIdentifier, owner) ? current : null;
    }

    private static readonly TimeSpan SiblingWriteGrace = TimeSpan.FromMilliseconds(500);

    /// <summary>Ответы, которыми сервер отвергает сам refresh-токен (просрочен, отозван, неверен).</summary>
    private static bool IsRejection(System.Net.HttpStatusCode status) =>
        status is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden;
}
