using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.JSInterop;

namespace Frontend.Shared.Services;

/// <summary>
/// Хранение пары токенов (access + refresh). Обычно в localStorage; на «чужом компьютере» —
/// в sessionStorage, чтобы вход пропадал вместе с вкладкой. Читаем сначала sessionStorage.
/// </summary>
public class TokenStore(IJSRuntime js)
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    internal long Version { get; private set; }

    internal ValueTask<bool> AcquireRefreshAsync() => js.InvokeAsync<bool>("fcPwa.acquireRefresh");
    internal ValueTask ReleaseRefreshAsync() => js.InvokeVoidAsync("fcPwa.releaseRefresh");

    private const string PAIR_KEY = "fc_session";
    private const int SECRET_BYTES = 32;
    private sealed record Session(string Access, string Refresh, string Secret);

    internal async Task<bool> IsSharedAsync() =>
        await ReadSessionAsync("sessionStorage") is not null;

    internal async Task<bool> TryRotateAsync(long version, string original, bool shared, string? access, string? refresh)
    {
        await _changes.WaitAsync();
        try
        {
            if (version != Version || original != await GetRefreshTokenAsync() || shared != await IsSharedAsync())
            {
                return false;
            }
            if (access is null || refresh is null)
            {
                await ClearCoreAsync();
            }
            else
            {
                await WriteAsync(access, refresh, shared);
            }
            return true;
        }
        finally
        {
            _changes.Release();
        }
    }

    private const string AccessKey = "access_token";
    private const string RefreshKey = "refresh_token";

    /// <summary>Access-токен (для Authorization и состояния аутентификации).</summary>
    public async Task<string?> GetTokenAsync() => (await CurrentAsync())?.Access;
    public async Task<string?> GetRefreshTokenAsync() => (await CurrentAsync())?.Refresh;

    internal async Task<string?> RetrySecretAsync(string expected)
    {
        await _changes.WaitAsync();
        try
        {
            Session? pair = await CurrentAsync();
            if (pair?.Refresh != expected)
            {
                return null;
            }
            if (pair.Secret.Length > 0)
            {
                return pair.Secret;
            }
            return await WriteAsync(pair.Access, pair.Refresh, await IsSharedAsync(), prepareRetry: true);
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task<Session?> CurrentAsync() =>
        await ReadSessionAsync("sessionStorage") ?? await ReadSessionAsync("localStorage");

    private async Task<Session?> ReadSessionAsync(string storage)
    {
        string? json = await ReadAsync(storage, PAIR_KEY);
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                Session? pair = JsonSerializer.Deserialize<Session>(json);
                if (pair is { Access: not null, Refresh.Length: > 0, Secret.Length: 0 or SECRET_BYTES * 2 })
                {
                    return pair;
                }
            }
            catch (JsonException)
            {
                // A damaged record cannot be repaired by network retries.
            }
            await js.InvokeVoidAsync($"{storage}.removeItem", PAIR_KEY);
            return null;
        }
        string? access = await ReadAsync(storage, AccessKey);
        string? refresh = await ReadAsync(storage, RefreshKey);
        if (string.IsNullOrEmpty(access) && string.IsNullOrEmpty(refresh))
        {
            return null;
        }
        return new Session(access ?? "", refresh ?? "", "");
    }

    /// <param name="sharedComputer">
    /// true — только на эту вкладку; false — запомнить; null (обновление токена) — там же, где лежит текущий вход.
    /// </param>
    public async Task SetTokensAsync(string accessToken, string refreshToken, bool? sharedComputer = null)
    {
        await _changes.WaitAsync();
        try
        {
            Version++;
            await WriteAsync(accessToken, refreshToken, sharedComputer ?? await IsSharedAsync());
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task<string> WriteAsync(string accessToken, string refreshToken, bool session, bool prepareRetry = false)
    {
        var (target, other) = session ? ("sessionStorage", "localStorage") : ("localStorage", "sessionStorage");
        Session pair = new(accessToken, refreshToken, prepareRetry
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(SECRET_BYTES)) : string.Empty);
        await js.InvokeVoidAsync($"{target}.setItem", PAIR_KEY, JsonSerializer.Serialize(pair));
        await js.InvokeVoidAsync($"{target}.removeItem", AccessKey);
        await js.InvokeVoidAsync($"{target}.removeItem", RefreshKey);
        await js.InvokeVoidAsync($"{other}.removeItem", PAIR_KEY);
        await js.InvokeVoidAsync($"{other}.removeItem", AccessKey);
        await js.InvokeVoidAsync($"{other}.removeItem", RefreshKey);
        return pair.Secret;
    }

    /// <summary>Удаляет черновики форума и опросов этого браузера (при явном выходе из аккаунта).</summary>
    public async Task ClearDraftsAsync()
    {
        // Выход не должен сорваться из-за необязательной очистки: любые сбои JS здесь проглатываются.
        try
        {
            var module = await js.InvokeAsync<IJSObjectReference?>("import", "./_content/Frontend.Shared/community.js");
            if (module is null) return;
            await using (module)
                await module.InvokeVoidAsync("clearDrafts");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException) { }
    }

    public async Task ClearAsync()
    {
        await _changes.WaitAsync();
        try
        {
            Version++;
            await ClearCoreAsync();
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task ClearCoreAsync()
    {
        await js.InvokeVoidAsync("localStorage.removeItem", PAIR_KEY);
        await js.InvokeVoidAsync("sessionStorage.removeItem", PAIR_KEY);
        await js.InvokeVoidAsync("localStorage.removeItem", AccessKey);
        await js.InvokeVoidAsync("localStorage.removeItem", RefreshKey);
        await js.InvokeVoidAsync("sessionStorage.removeItem", AccessKey);
        await js.InvokeVoidAsync("sessionStorage.removeItem", RefreshKey);
    }

    private async Task<string?> ReadAsync(string storage, string key) =>
        await js.InvokeAsync<string?>($"{storage}.getItem", key);
}
