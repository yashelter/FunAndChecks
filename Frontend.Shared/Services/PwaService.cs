using Frontend.Shared.Api;
using Frontend.Shared.Community;
using Microsoft.JSInterop;

namespace Frontend.Shared.Services;

/// <summary>Координирует Service Worker (обновления приложения) и Web Push подписки.</summary>
public sealed class PwaService(IJSRuntime js, PushApi pushApi, TokenStore? tokens = null) : IDisposable
{
    private DotNetObjectReference<PwaService>? _dotNetRef;
    private Task? _initTask;
    private string? _publicKey;
    private int _pushVersion;

    public event Action? StateChanged;

    public bool Initialized { get; private set; }
    public bool UpdateAvailable { get; private set; }
    public bool UpdateDismissed { get; private set; }
    public bool ShowUpdateBanner => UpdateAvailable && !UpdateDismissed;

    public bool PushSupported { get; private set; }
    public bool PushConfigured { get; private set; }
    public bool PushEnabled { get; private set; }
    public string PushPermission { get; private set; } = "default";
    public bool IsBusy { get; private set; }

    public Task InitializeAsync(CancellationToken ct = default) =>
        _initTask ??= InitializeCoreAsync(ct);

    private async Task InitializeCoreAsync(CancellationToken ct)
    {
        try
        {
            _dotNetRef ??= DotNetObjectReference.Create(this);
            var init = await js.InvokeAsync<PwaInitResult>("fcPwa.init", ct, _dotNetRef);
            UpdateAvailable = init.UpdateAvailable;
            PushSupported = init.PushSupported;
        }
        catch (JSException)
        {
            PushSupported = false;
        }
        catch (InvalidOperationException)
        {
            // Игнорируем при пререндере или размонтировании.
        }
        finally
        {
            Initialized = true;
            StateChanged?.Invoke();
        }
    }

    [JSInvokable]
    public void OnUpdateAvailable()
    {
        UpdateAvailable = true;
        UpdateDismissed = false;
        StateChanged?.Invoke();
    }

    public void DismissUpdate()
    {
        UpdateDismissed = true;
        StateChanged?.Invoke();
    }

    public async Task ApplyUpdateAsync()
    {
        try
        {
            await js.InvokeAsync<bool>("fcPwa.applyUpdate");
        }
        catch (JSException)
        {
        }
    }

    public async Task RefreshPushStateAsync(CancellationToken ct = default)
    {
        if (tokens is not null && await tokens.IsSharedAsync())
        {
            PushEnabled = false;
            PushConfigured = false;
            StateChanged?.Invoke();
            return;
        }
        PushJsState? browserState = null;
        try
        {
            browserState = await js.InvokeAsync<PushJsState>("fcPwa.getPushState", ct);
            PushSupported = browserState.Supported;
            PushPermission = browserState.Permission ?? "default";
        }
        catch (JSException)
        {
            PushSupported = false;
            PushPermission = "unsupported";
        }

        try
        {
            var config = await pushApi.GetConfigAsync(ct);
            _publicKey = config.PublicKey;
            PushConfigured = config.Enabled && !string.IsNullOrWhiteSpace(config.PublicKey);
        }
        catch (ApiException)
        {
            PushConfigured = false;
            _publicKey = null;
        }

        PushEnabled = PushSupported &&
                      PushConfigured &&
                      string.Equals(PushPermission, "granted", StringComparison.Ordinal) &&
                      browserState?.Subscription is not null;

        StateChanged?.Invoke();
    }

    public async Task<(bool Ok, string? Error)> EnablePushAsync(CancellationToken ct = default)
    {
        int version = _pushVersion;
        if (tokens is not null && await tokens.IsSharedAsync())
        {
            return (false, CommunityText.T("На общем компьютере push отключён.", "Push is disabled on shared computers."));
        }
        if (IsBusy) return (false, null);
        IsBusy = true;
        StateChanged?.Invoke();

        try
        {
            if (string.IsNullOrWhiteSpace(_publicKey))
            {
                await RefreshPushStateAsync(ct);
            }

            if (!PushSupported)
            {
                return (false, CommunityText.T("Браузер не поддерживает push-уведомления.", "Push notifications are not supported by this browser."));
            }

            if (!PushConfigured || string.IsNullOrWhiteSpace(_publicKey))
            {
                return (false, CommunityText.T("Push-уведомления не настроены на сервере.", "Push notifications are not configured on the server."));
            }

            var result = await js.InvokeAsync<PushSubscribeJsResult>("fcPwa.subscribePush", ct, _publicKey);
            PushPermission = result.Permission ?? PushPermission;

            if (!result.Ok || result.Subscription is null)
            {
                var msg = string.Equals(PushPermission, "denied", StringComparison.Ordinal)
                    ? CommunityText.T("Доступ к уведомлениям заблокирован в настройках браузера.", "Notifications are blocked in your browser settings.")
                    : CommunityText.T("Не удалось оформить push-подписку.", "Could not enable push notifications.");
                return (false, msg);
            }

            if (version != _pushVersion)
            {
                await DetachAsync();
                return (false, null);
            }

            await pushApi.SubscribeAsync(
                new PushSubscribeRequest(
                    result.Subscription.Endpoint,
                    result.Subscription.P256dh,
                    result.Subscription.Auth),
                ct);

            if (version != _pushVersion)
            {
                await DetachAsync();
                return (false, null);
            }
            PushEnabled = true;
            return (true, null);
        }
        catch (ApiException ex)
        {
            return (false, ex.Message);
        }
        catch (JSException)
        {
            return (false, CommunityText.T("Не удалось включить push-уведомления.", "Could not enable push notifications."));
        }
        finally
        {
            IsBusy = false;
            StateChanged?.Invoke();
        }
    }

    internal async Task DetachAsync()
    {
        _pushVersion++;
        PushEnabled = false;
        try
        {
            PushUnsubscribeJsResult result = await js.InvokeAsync<PushUnsubscribeJsResult>("fcPwa.unsubscribePush");
            if (!string.IsNullOrEmpty(result.Endpoint))
            {
                await pushApi.UnsubscribeAsync(new PushUnsubscribeRequest(result.Endpoint));
            }
        }
        catch (Exception ex) when (ex is JSException or ApiException or HttpRequestException or OperationCanceledException)
        {
            // Logout must still clear local credentials when offline.
        }
    }

    public async Task<(bool Ok, string? Error)> DisablePushAsync(CancellationToken ct = default)
    {
        if (IsBusy) return (false, null);
        IsBusy = true;
        StateChanged?.Invoke();

        try
        {
            var result = await js.InvokeAsync<PushUnsubscribeJsResult>("fcPwa.unsubscribePush", ct);
            if (!string.IsNullOrWhiteSpace(result.Endpoint))
            {
                await pushApi.UnsubscribeAsync(new PushUnsubscribeRequest(result.Endpoint), ct);
            }

            PushEnabled = false;
            return (true, null);
        }
        catch (ApiException ex)
        {
            return (false, ex.Message);
        }
        catch (JSException)
        {
            return (false, CommunityText.T("Не удалось отключить push-уведомления.", "Could not disable push notifications."));
        }
        finally
        {
            IsBusy = false;
            StateChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        _dotNetRef?.Dispose();
        _dotNetRef = null;
    }

    private sealed record PwaInitResult(bool UpdateAvailable, bool PushSupported);
    private sealed record PushJsSubscription(string Endpoint, string P256dh, string Auth);
    private sealed record PushJsState(bool Supported, string? Permission, PushJsSubscription? Subscription);
    private sealed record PushSubscribeJsResult(bool Ok, string? Permission, PushJsSubscription? Subscription);
    private sealed record PushUnsubscribeJsResult(bool Ok, string? Endpoint);
}
