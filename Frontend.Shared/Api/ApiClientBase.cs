using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

/// <summary>Базовые помощники для типизированных клиентов: вызов + разбор ошибок ProblemDetails.</summary>
public abstract class ApiClientBase(HttpClient http, IStringLocalizer<AppStrings> loc)
{
    protected HttpClient Http { get; } = http;
    protected IStringLocalizer<AppStrings> Loc { get; } = loc;

    protected Task<T> GetAsync<T>(string url, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.GetAsync(url, ct);
            await response.EnsureSuccessAsync(Loc);
            return await ReadRequiredAsync<T>(response, ct);
        }, ct);

    /// <summary>То же, но с разбором сгенерированным кодом — для больших ответов (см. <see cref="ResultsJsonContext"/>).</summary>
    protected Task<T> GetAsync<T>(string url, JsonTypeInfo<T> typeInfo, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.GetAsync(url, ct);
            await response.EnsureSuccessAsync(Loc);
            return RequireBody(await response.Content.ReadFromJsonAsync(typeInfo, ct));
        }, ct);

    protected Task<TRes> PostAsync<TRes>(string url, object body, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.PostAsJsonAsync(url, body, ct);
            await response.EnsureSuccessAsync(Loc);
            return await ReadRequiredAsync<TRes>(response, ct);
        }, ct);

    protected Task PostAsync(string url, object? body = null, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = body is null
                ? await Http.PostAsync(url, content: null, ct)
                : await Http.PostAsJsonAsync(url, body, ct);
            await response.EnsureSuccessAsync(Loc);
        }, ct);

    protected Task<TRes> PutAsync<TRes>(string url, object body, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.PutAsJsonAsync(url, body, ct);
            await response.EnsureSuccessAsync(Loc);
            return await ReadRequiredAsync<TRes>(response, ct);
        }, ct);

    protected Task PutAsync(string url, object? body = null, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = body is null
                ? await Http.PutAsync(url, content: null, ct)
                : await Http.PutAsJsonAsync(url, body, ct);
            await response.EnsureSuccessAsync(Loc);
        }, ct);

    protected Task PatchAsync(string url, object body, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.PatchAsJsonAsync(url, body, ct);
            await response.EnsureSuccessAsync(Loc);
        }, ct);

    protected Task DeleteAsync(string url, CancellationToken ct = default) =>
        ExecuteAsync(async () =>
        {
            using var response = await Http.DeleteAsync(url, ct);
            await response.EnsureSuccessAsync(Loc);
        }, ct);

    /// <summary>Успешный ответ обязан содержать JSON-тело — иначе это контрактная ошибка сервера.</summary>
    private async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, CancellationToken ct) =>
        RequireBody(await response.Content.ReadFromJsonAsync<T>(ct));

    private T RequireBody<T>(T? result) =>
        result ?? throw new ApiException(
            HttpStatusCode.InternalServerError,
            string.Format(Loc["Common_UnknownError"].Value, Loc["Common_EmptyResponseError"].Value));

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> action, CancellationToken ct) =>
        await GuardAsync(action, Loc, ct);

    private async Task ExecuteAsync(Func<Task> action, CancellationToken ct) =>
        await GuardAsync(async () => { await action(); return 0; }, Loc, ct);

    /// <summary>
    /// Обёртка вызова API: сетевые сбои и таймауты превращаются в <see cref="ApiException"/>
    /// с локализованным сообщением. Используется и вне типизированных клиентов
    /// (например, <see cref="Services.AuthService"/>).
    /// </summary>
    public static async Task<T> GuardAsync<T>(Func<Task<T>> action, IStringLocalizer<AppStrings> loc, CancellationToken ct = default)
    {
        try
        {
            return await action();
        }
        catch (ApiException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            throw new ApiException(HttpStatusCode.ServiceUnavailable, loc["Common_NetworkError"].Value);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Отменил сам вызывающий (уход со страницы и т.п.) — прокидываем, это не ошибка API.
            throw;
        }
        catch (OperationCanceledException)
        {
            // HttpClient timeout тоже приходит как TaskCanceledException, но токен не отменён —
            // это сетевая проблема, а не отмена запроса.
            throw new ApiException(HttpStatusCode.ServiceUnavailable, loc["Common_NetworkError"].Value);
        }
        catch (Exception ex)
        {
            throw new ApiException(HttpStatusCode.InternalServerError, string.Format(loc["Common_UnknownError"].Value, ex.Message));
        }
    }
}
