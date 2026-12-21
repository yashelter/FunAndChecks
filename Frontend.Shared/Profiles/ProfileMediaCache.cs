using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace Frontend.Shared.Profiles;

/// <summary>
/// Кеш медиа профиля и достижений: одновременно не более двух загрузок; незавершённая загрузка отменяется, когда
/// уходит с экрана, а уже загруженные blob-адреса удерживаются в ограниченном LRU-кеше до смены аккаунта.
/// </summary>
public sealed class ProfileMediaCache : IAsyncDisposable
{
    public const int DefaultMaxIdleEntries = 64;

    private readonly ProfileApi _api;
    private readonly IJSRuntime _js;
    private readonly AuthenticationStateProvider _authentication;
    private readonly int _maxIdleEntries;
    private readonly Dictionary<(Guid Id, bool Poster), Entry> _entries = [];
    private readonly LinkedList<Entry> _idle = new();
    private readonly SemaphoreSlim _transfers = new(2, 2);
    private CancellationTokenSource _accountLifetime = new();
    private IJSObjectReference? _module;
    private Task<IJSObjectReference>? _import;
    private string? _account;
    private bool _initialized;
    private bool _disposed;
    private int _stateVersion;

    [ActivatorUtilitiesConstructor]
    public ProfileMediaCache(ProfileApi api, IJSRuntime js, AuthenticationStateProvider authentication)
        : this(api, js, authentication, DefaultMaxIdleEntries)
    {
    }

    public ProfileMediaCache(ProfileApi api, IJSRuntime js, AuthenticationStateProvider authentication, int maxIdleEntries)
    {
        _api = api;
        _js = js;
        _authentication = authentication;
        _maxIdleEntries = Math.Max(0, maxIdleEntries);
        authentication.AuthenticationStateChanged += AccountChanged;
    }

    public Task<MediaBlobLease> AcquireAsync(MediaDto media, bool poster, CancellationToken cancellationToken = default) =>
        AcquireAsync(media, poster, publicMedia: false, cancellationToken);

    /// <param name="publicMedia">
    /// true для медиа достижений (<c>api/achievements/media/{id}</c>, анонимный доступ и иммутабельный HTTP-кеш);
    /// false для приватных аватаров (<c>api/media/{id}</c>).
    /// </param>
    /// <param name="cancellationToken">
    /// Отмена со стороны потребителя (ушёл с экрана, уничтожен). Общая незавершённая загрузка прерывается, только когда
    /// её больше никто не ждёт: иначе быстрая прокрутка оставляла бы впереди очередь ненужных скачиваний.
    /// </param>
    public async Task<MediaBlobLease> AcquireAsync(MediaDto media, bool poster, bool publicMedia, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_initialized)
        {
            _initialized = true;
            _account = (await _authentication.GetAuthenticationStateAsync()).User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }

        var key = (media.Id, poster);
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry(key)
            {
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_accountLifetime.Token),
                References = 1
            };
            _entries[key] = entry;
            entry.Load = LoadAsync(media, poster, publicMedia, entry.Cancellation.Token);
        }
        else
        {
            if (entry.IdleNode is not null)
            {
                _idle.Remove(entry.IdleNode);
                entry.IdleNode = null;
            }
            entry.References++;
        }

        try
        {
            string url = await entry.Load.WaitAsync(cancellationToken);
            return new MediaBlobLease(url, invalidate => ReleaseAsync(entry, invalidate));
        }
        catch
        {
            await ReleaseAsync(entry, invalidate: false);
            throw;
        }
    }

    private async Task<string> LoadAsync(MediaDto media, bool poster, bool publicMedia, CancellationToken ct)
    {
        await _transfers.WaitAsync(ct);
        try
        {
            Task<IJSObjectReference> import = _import ??= _js.InvokeAsync<IJSObjectReference>("import", ProfileMediaModule.Url).AsTask();
            try
            {
                _module = await import;
            }
            catch
            {
                if (ReferenceEquals(_import, import))
                {
                    _import = null;
                }
                throw;
            }

            string? url = null;
            async Task ReadStreamAsync(Stream stream)
            {
                using var reference = new DotNetStreamReference(stream, leaveOpen: true);
                url = await _module.InvokeAsync<string>("objectUrl", ct, reference, poster ? "image/webp" : media.ContentType);
            }

            if (publicMedia)
            {
                await _api.ConsumeAchievementMediaAsync(media.Id, poster, ReadStreamAsync, ct);
            }
            else
            {
                await _api.ConsumeMediaAsync(media.Id, poster, ReadStreamAsync, ct);
            }

            if (ct.IsCancellationRequested)
            {
                if (url is not null) await _module.InvokeVoidAsync("release", url);
                ct.ThrowIfCancellationRequested();
            }
            return url!;
        }
        finally
        {
            _transfers.Release();
        }
    }

    private async ValueTask ReleaseAsync(Entry entry, bool invalidate)
    {
        if (entry.Released) return;
        if (invalidate)
        {
            entry.Invalidated = true;
            if (_entries.GetValueOrDefault(entry.Key) == entry)
            {
                _entries.Remove(entry.Key);
            }
        }

        if (--entry.References > 0) return;

        if (!_disposed &&
            !entry.Invalidated &&
            _maxIdleEntries > 0 &&
            entry.Load.IsCompletedSuccessfully &&
            _entries.GetValueOrDefault(entry.Key) == entry)
        {
            entry.IdleNode = _idle.AddLast(entry);
            while (_idle.Count > _maxIdleEntries)
            {
                Entry oldest = _idle.First!.Value;
                _idle.RemoveFirst();
                oldest.IdleNode = null;
                await EvictAsync(oldest);
            }
            return;
        }

        await EvictAsync(entry);
    }

    private async ValueTask EvictAsync(Entry entry)
    {
        if (entry.Released) return;
        entry.Released = true;
        if (entry.IdleNode is not null)
        {
            _idle.Remove(entry.IdleNode);
            entry.IdleNode = null;
        }
        if (_entries.GetValueOrDefault(entry.Key) == entry)
        {
            _entries.Remove(entry.Key);
        }

        // Больше никто не ждёт: незавершённая загрузка (в том числе ещё ждущая слота) прерывается.
        entry.Cancellation?.Cancel();
        try
        {
            string url = await entry.Load;
            if (_module is not null) await _module.InvokeVoidAsync("release", url);
        }
        catch (Exception ex) when (ex is OperationCanceledException or JSException or Frontend.Shared.Api.ApiException) { }
        finally
        {
            entry.Cancellation?.Dispose();
        }
    }

    private async void AccountChanged(Task<AuthenticationState> pending)
    {
        var version = ++_stateVersion;
        try
        {
            var account = (await pending).User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (_disposed || version != _stateVersion) return;
            if (_initialized && account == _account) return;
            _account = account;
            _initialized = true;
            await ClearAsync();
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or ObjectDisposedException) { }
    }

    /// <summary>
    /// Все ссылки отозваны (смена аккаунта). Показанные медиа держат уже мёртвый blob-адрес —
    /// они подписываются и перезагружаются, иначе на месте аватара остаётся пустота.
    /// </summary>
    public event Action? Cleared;

    private async Task ClearAsync()
    {
        _accountLifetime.Cancel();
        _accountLifetime.Dispose();
        _accountLifetime = new();
        _idle.Clear();
        var entries = _entries.Values.ToArray();
        _entries.Clear();
        foreach (Entry entry in entries)
        {
            entry.IdleNode = null;
            entry.Released = true;
        }
        foreach (Entry entry in entries)
        {
            try
            {
                string url = await entry.Load;
                if (_module is not null)
                {
                    await _module.InvokeVoidAsync("release", url);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or JSException or Frontend.Shared.Api.ApiException) { }
            finally
            {
                entry.Cancellation?.Dispose();
            }
        }
        if (entries.Length > 0 && !_disposed) Cleared?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _authentication.AuthenticationStateChanged -= AccountChanged;
        await ClearAsync();
        _accountLifetime.Cancel();
        _accountLifetime.Dispose();
        if (_module is not null) await _module.DisposeAsync();
        _transfers.Dispose();
    }

    private sealed class Entry((Guid Id, bool Poster) key)
    {
        public (Guid Id, bool Poster) Key { get; } = key;
        public Task<string> Load { get; set; } = Task.FromResult("");
        public CancellationTokenSource? Cancellation { get; init; }
        public LinkedListNode<Entry>? IdleNode { get; set; }
        public int References { get; set; }
        public bool Released { get; set; }
        public bool Invalidated { get; set; }
    }
}

public sealed class MediaBlobLease : IAsyncDisposable
{
    private readonly Func<bool, ValueTask> _release;
    private bool _disposed;

    public MediaBlobLease(string url, Func<ValueTask> release)
        : this(url, _ => release())
    {
    }

    public MediaBlobLease(string url, Func<bool, ValueTask> release)
    {
        Url = url;
        _release = release;
    }

    public string Url { get; }

    public ValueTask InvalidateAsync() => ReleaseCoreAsync(invalidate: true);

    public ValueTask DisposeAsync() => ReleaseCoreAsync(invalidate: false);

    private async ValueTask ReleaseCoreAsync(bool invalidate)
    {
        if (_disposed) return;
        _disposed = true;
        await _release(invalidate);
    }
}
