using Microsoft.AspNetCore.SignalR.Client;

namespace Frontend.Shared.Services;

public static class HubRecovery
{
    private const int MAX_DELAY_SECONDS = 30;
    private const int INITIAL_DELAY_SECONDS = 2;

    public static Task StartAsync(HubConnection hub, Func<bool> current, Func<bool, Task> subscribe,
        CancellationToken cancellationToken = default)
    {
        int generation = 0;
        hub.Closed += _ => ConnectAsync(true, true);
        hub.Reconnected += _ => ConnectAsync(true, false);
        return ConnectAsync(false, false);

        async Task ConnectAsync(bool recovering, bool delay)
        {
            int attempt = Interlocked.Increment(ref generation);
            int seconds = INITIAL_DELAY_SECONDS;
            bool Active() => !cancellationToken.IsCancellationRequested && current() &&
                attempt == Volatile.Read(ref generation);

            while (Active())
            {
                try
                {
                    if (delay)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(seconds + Random.Shared.NextDouble()), cancellationToken);
                        if (!Active())
                        {
                            return;
                        }
                        seconds = Math.Min(MAX_DELAY_SECONDS, seconds * 2);
                    }
                    if (hub.State == HubConnectionState.Disconnected)
                    {
                        await hub.StartAsync(cancellationToken);
                    }
                    if (Active() && hub.State == HubConnectionState.Connected)
                    {
                        await subscribe(recovering);
                    }
                    return;
                }
                catch (OperationCanceledException) when (!Active())
                {
                    return;
                }
                catch (Exception ex)
                {
                    // A failed live channel must not block the HTTP page or its lifecycle lock.
                    System.Diagnostics.Debug.WriteLine($"Live subscription failed: {ex.Message}");
                    if (!recovering)
                    {
                        _ = ConnectAsync(true, true);
                        return;
                    }
                    delay = true;
                }
            }
        }
    }
}
