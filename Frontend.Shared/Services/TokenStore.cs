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

    internal async Task<bool> IsSharedAsync() =>
        !string.IsNullOrEmpty(await ReadAsync("sessionStorage", RefreshKey));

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
    public Task<string?> GetTokenAsync() => GetAsync(AccessKey);

    public Task<string?> GetRefreshTokenAsync() => GetAsync(RefreshKey);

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

    private async Task WriteAsync(string accessToken, string refreshToken, bool session)
    {
        var (target, other) = session ? ("sessionStorage", "localStorage") : ("localStorage", "sessionStorage");
        await js.InvokeVoidAsync($"{target}.setItem", AccessKey, accessToken);
        await js.InvokeVoidAsync($"{target}.setItem", RefreshKey, refreshToken);
        await js.InvokeVoidAsync($"{other}.removeItem", AccessKey);
        await js.InvokeVoidAsync($"{other}.removeItem", RefreshKey);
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
        await js.InvokeVoidAsync("localStorage.removeItem", AccessKey);
        await js.InvokeVoidAsync("localStorage.removeItem", RefreshKey);
        await js.InvokeVoidAsync("sessionStorage.removeItem", AccessKey);
        await js.InvokeVoidAsync("sessionStorage.removeItem", RefreshKey);
    }

    private async Task<string?> GetAsync(string key) =>
        await ReadAsync("sessionStorage", key) is { Length: > 0 } value ? value : await ReadAsync("localStorage", key);

    private async Task<string?> ReadAsync(string storage, string key)
    {
        try
        {
            return await js.InvokeAsync<string?>($"{storage}.getItem", key);
        }
        catch
        {
            return null;
        }
    }
}
