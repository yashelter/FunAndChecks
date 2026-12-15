using System.Collections.Concurrent;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Queues;

namespace FunAndChecks.Infrastructure.Caching;

/// <summary>
/// In-memory кэш снимков открытых очередей для студентов (<c>adminId == null</c>):
/// полосатые замки (single-flight), счётчик поколений против гонок инвалидации и
/// короткий страховочный TTL (15 сек) на случай редких косвенных правок (имя преподавателя и т.п.).
/// </summary>
public sealed class QueueDetailsCacheService(TimeSpan? ttl = null) : IQueueDetailsCache
{
    private const int MaxRebuildAttempts = 5;
    private const int LockStripes = 64;
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(15);

    private readonly TimeSpan _ttl = ttl ?? DefaultTtl;
    private readonly ConcurrentDictionary<int, CacheEntry> _cache = new();
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly long[] _generations = new long[LockStripes];
    private long _epoch;
    private long _nextSweep;

    private sealed record CacheEntry(QueueDetailsDto Details, DateTime ExpiresAtUtc);

    public async Task<QueueDetailsDto> GetOrAddAsync(int eventId, Func<Task<QueueDetailsDto>> factory)
    {
        if (TryGetFresh(eventId, out var cached))
            return cached;

        var semaphore = _locks[(int)((uint)eventId % LockStripes)];
        await semaphore.WaitAsync();
        try
        {
            if (TryGetFresh(eventId, out cached))
                return cached;

            for (var attempt = 1; ; attempt++)
            {
                var generation = Generation(eventId);
                var details = await factory();

                if (generation == Generation(eventId))
                {
                    var entry = new CacheEntry(details, DateTime.UtcNow + _ttl);
                    SweepExpired();
                    _cache[eventId] = entry;
                    if (generation != Generation(eventId))
                        _cache.TryRemove(new KeyValuePair<int, CacheEntry>(eventId, entry));
                    return details;
                }

                if (TryGetFresh(eventId, out cached))
                    return cached;

                if (attempt >= MaxRebuildAttempts)
                    return details;
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    private void SweepExpired()
    {
        DateTime now = DateTime.UtcNow;
        long scheduled = Volatile.Read(ref _nextSweep);
        if (scheduled > now.Ticks || Interlocked.CompareExchange(ref _nextSweep, (now + _ttl).Ticks, scheduled) != scheduled)
        {
            return;
        }
        foreach (KeyValuePair<int, CacheEntry> pair in _cache)
        {
            if (pair.Value.ExpiresAtUtc <= now)
            {
                _cache.TryRemove(pair);
            }
        }
    }

    public void Invalidate(int eventId)
    {
        Interlocked.Increment(ref _generations[(uint)eventId % LockStripes]);
        _cache.TryRemove(eventId, out _);
    }

    public void InvalidateBySubject(int subjectId)
    {
        Interlocked.Increment(ref _epoch);
        foreach (var pair in _cache)
        {
            if (pair.Value.Details.SubjectId == subjectId)
                Invalidate(pair.Key);
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _epoch);
        _cache.Clear();
    }

    private bool TryGetFresh(int eventId, out QueueDetailsDto details)
    {
        if (_cache.TryGetValue(eventId, out var entry) && entry.ExpiresAtUtc > DateTime.UtcNow)
        {
            details = entry.Details;
            return true;
        }
        details = null!;
        return false;
    }

    private (long Epoch, long Stripe) Generation(int eventId) =>
        (Volatile.Read(ref _epoch), Volatile.Read(ref _generations[(uint)eventId % LockStripes]));
}
