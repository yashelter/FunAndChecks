using System.Collections.Concurrent;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Results;

namespace FunAndChecks.Infrastructure.Caching;

/// <summary>
/// Потокобезопасный in-memory кэш таблиц результатов.
/// Заполняется лениво при чтении и инвалидируется по событиям изменений —
/// без фонового пересчёта по таймеру.
/// </summary>
public class ResultsCacheService(IQueueDetailsCache? queueDetailsCache = null) : IResultsCacheService
{
    /// <summary>
    /// Верхняя граница перестроений одного предмета за вызов: при непрерывном шторме
    /// инвалидаций лучше отдать свежепостроенный (возможно, чуть устаревший) результат,
    /// чем строить бесконечно.
    /// </summary>
    private const int MaxRebuildAttempts = 5;

    /// <summary>
    /// Число замков построения. Замки разделены по предметам полосами, а не созданы на каждый ID:
    /// запросы к произвольным (в том числе несуществующим) ID не должны увеличивать память.
    /// </summary>
    private const int LockStripes = 64;

    private readonly ConcurrentDictionary<int, SubjectResultsDto> _cache = new();
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, LockStripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly long[] _generations = new long[LockStripes];
    private long _epoch;

    public SubjectResultsDto? GetResults(int subjectId) =>
        _cache.TryGetValue(subjectId, out var results) ? results : null;

    public async Task<SubjectResultsDto> GetOrAddAsync(int subjectId, Func<Task<SubjectResultsDto>> factory)
    {
        if (_cache.TryGetValue(subjectId, out var cached))
            return cached;

        var semaphore = _locks[(int)((uint)subjectId % LockStripes)];
        await semaphore.WaitAsync();
        try
        {
            if (_cache.TryGetValue(subjectId, out cached))
                return cached;

            for (var attempt = 1; ; attempt++)
            {
                var subjectGeneration = Generation(subjectId);
                var results = await factory();

                if (subjectGeneration == Generation(subjectId))
                {
                    _cache[subjectId] = results;
                    // Invalidate мог пройти между проверкой и публикацией: он сначала увеличивает поколение,
                    // затем удаляет запись. Если поколение уже другое, снимаем именно свою (устаревшую) запись.
                    if (subjectGeneration != Generation(subjectId))
                        _cache.TryRemove(new KeyValuePair<int, SubjectResultsDto>(subjectId, results));
                    return results;
                }

                if (_cache.TryGetValue(subjectId, out cached))
                    return cached;

                if (attempt >= MaxRebuildAttempts)
                {
                    // Не публикуем в кэш: последнее построение могло устареть
                    // во время шторма инвалидаций — просто отдаём его вызывающему.
                    return results;
                }
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    public void Invalidate(int subjectId)
    {
        Interlocked.Increment(ref _generations[(uint)subjectId % LockStripes]);
        _cache.TryRemove(subjectId, out _);
        queueDetailsCache?.InvalidateBySubject(subjectId);
    }

    public void Clear()
    {
        Interlocked.Increment(ref _epoch);
        _cache.Clear();
        queueDetailsCache?.Clear();
    }

    private (long Epoch, long Stripe) Generation(int subjectId) =>
        (Volatile.Read(ref _epoch), Volatile.Read(ref _generations[(uint)subjectId % LockStripes]));
}
