using FluentAssertions;
using FunAndChecks.Application.Queues;
using FunAndChecks.Infrastructure.Caching;
using Xunit;

namespace FunAndChecks.Tests.Caching;

public class QueueDetailsCacheTests
{
    private static QueueDetailsDto MakeDetails(int eventId, int subjectId, string name = "Queue") =>
        new(eventId, name, "Subj", subjectId, DateTime.UtcNow, true, []);

    [Fact]
    public async Task GetOrAddAsync_DeduplicatesConcurrentRequests()
    {
        var cache = new QueueDetailsCacheService(TimeSpan.FromSeconds(15));
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<QueueDetailsDto> Factory()
        {
            Interlocked.Increment(ref calls);
            await gate.Task;
            return MakeDetails(10, 1);
        }

        var tasks = Enumerable.Range(0, 8).Select(_ => cache.GetOrAddAsync(10, Factory)).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        calls.Should().Be(1);
        results.Should().OnlyContain(r => r.EventId == 10);
    }

    [Fact]
    public async Task Invalidate_And_ResultsCacheCascade_EvictAffectedQueues()
    {
        var queueCache = new QueueDetailsCacheService(TimeSpan.FromSeconds(15));
        var resultsCache = new ResultsCacheService(queueCache);
        var calls10 = 0;
        var calls20 = 0;

        await queueCache.GetOrAddAsync(10, () => Task.FromResult(MakeDetails(10, subjectId: 1, $"v{++calls10}")));
        await queueCache.GetOrAddAsync(20, () => Task.FromResult(MakeDetails(20, subjectId: 2, $"v{++calls20}")));

        // Сброс предмета 1 инвалидирует только очередь 10, но оставляет очередь 20 в кэше.
        resultsCache.Invalidate(1);

        var q10 = await queueCache.GetOrAddAsync(10, () => Task.FromResult(MakeDetails(10, subjectId: 1, $"v{++calls10}")));
        var q20 = await queueCache.GetOrAddAsync(20, () => Task.FromResult(MakeDetails(20, subjectId: 2, $"v{++calls20}")));

        q10.EventName.Should().Be("v2");
        q20.EventName.Should().Be("v1");
        calls10.Should().Be(2);
        calls20.Should().Be(1);

        // Полный сброс результатов чистит и все очереди.
        resultsCache.Clear();
        var q20AfterClear = await queueCache.GetOrAddAsync(20, () => Task.FromResult(MakeDetails(20, subjectId: 2, $"v{++calls20}")));
        q20AfterClear.EventName.Should().Be("v2");
        calls20.Should().Be(2);
    }

    [Fact]
    public async Task SubjectInvalidationDuringFirstLoadDiscardsOldSnapshot()
    {
        QueueDetailsCacheService cache = new();
        int calls = 0;
        QueueDetailsDto result = await cache.GetOrAddAsync(5, () =>
        {
            if (++calls == 1)
            {
                cache.InvalidateBySubject(1);
            }
            return Task.FromResult(MakeDetails(5, 1, $"v{calls}"));
        });
        result.EventName.Should().Be("v2");
    }

    [Fact]
    public async Task Invalidate_EvictsSingleEvent()
    {
        var cache = new QueueDetailsCacheService(TimeSpan.FromSeconds(15));
        var calls = 0;

        var first = await cache.GetOrAddAsync(5, () => Task.FromResult(MakeDetails(5, 1, $"v{++calls}")));
        var cached = await cache.GetOrAddAsync(5, () => Task.FromResult(MakeDetails(5, 1, $"v{++calls}")));
        cache.Invalidate(5);
        var refreshed = await cache.GetOrAddAsync(5, () => Task.FromResult(MakeDetails(5, 1, $"v{++calls}")));

        first.EventName.Should().Be("v1");
        cached.EventName.Should().Be("v1");
        refreshed.EventName.Should().Be("v2");
        calls.Should().Be(2);
    }
}
