using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;

namespace Frontend.Shared.Services;

public sealed class SlotSessionSubscription(NavigationManager navigation, AuthService auth, Action reload) : IAsyncDisposable
{
    private const string SUBSCRIBE = "SubscribeToSession";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private HubConnection? _hub;
    public bool Connected => _hub?.State == HubConnectionState.Connected;
    private int? _connected;
    private int? _selected;
    private bool _disposed;

    public async Task SelectAsync(int? sessionId)
    {
        _selected = sessionId;
        await _gate.WaitAsync();
        try
        {
            if (_disposed || sessionId != _selected)
            {
                return;
            }
            if (_connected == sessionId && _hub?.State == HubConnectionState.Connected)
            {
                return;
            }
            if (_hub is not null)
            {
                await CloseAsync();
            }
            if (_disposed || sessionId is not int id || _selected != id)
            {
                return;
            }
            HubConnection hub = new HubConnectionBuilder()
                .WithUrl(navigation.ToAbsoluteUri("/apiHub/slotHub"), options => options.AccessTokenProvider = auth.GetTokenAsync)
                .WithAutomaticReconnect()
                .Build();
            _hub = hub;
            hub.On<int>("SessionChanged", changed =>
            {
                if (!_disposed && changed == _selected)
                {
                    reload();
                }
            });
            hub.Reconnected += async _ =>
            {
                if (!_disposed && _hub == hub && _selected == id)
                {
                    try
                    {
                        await hub.InvokeAsync(SUBSCRIBE, id, _life.Token);
                    }
                    finally
                    {
                        reload();
                    }
                }
            };
            try
            {
                _connected = id;
                await hub.StartAsync(_life.Token);
                await hub.InvokeAsync(SUBSCRIBE, id, _life.Token);
            }
            catch (Exception ex)
            {
                // Initial connection is optional. Data is still available via HTTP.
                System.Diagnostics.Debug.WriteLine(ex.Message);
                await CloseAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CloseAsync()
    {
        HubConnection? hub = _hub;
        _hub = null;
        _connected = null;
        if (hub is not null)
        {
            await hub.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _life.Cancel();
        await _gate.WaitAsync();
        try
        {
            await CloseAsync();
        }
        finally
        {
            _life.Dispose();
            _gate.Release();
        }
    }
}
