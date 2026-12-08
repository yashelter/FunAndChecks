using FluentAssertions;
using FunAndChecks.Common;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace FunAndChecks.Tests;

public class UserExistenceCacheTests
{
    [Fact]
    public async Task ExistsAsync_WhenTrue_CachesResultAndAvoidsRepeatedProbe()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var sut = new UserExistenceCache(memoryCache);
        var userId = Guid.NewGuid();
        var probeCalls = 0;

        var first = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(true);
        }, CancellationToken.None);

        var second = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(true);
        }, CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeTrue();
        probeCalls.Should().Be(1);
    }

    [Fact]
    public async Task ExistsAsync_WhenFalse_IsNotCached()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var sut = new UserExistenceCache(memoryCache);
        var userId = Guid.NewGuid();
        var probeCalls = 0;

        var first = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(false);
        }, CancellationToken.None);

        var second = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(true);
        }, CancellationToken.None);

        var third = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(false);
        }, CancellationToken.None);

        first.Should().BeFalse();
        second.Should().BeTrue();
        third.Should().BeTrue();
        probeCalls.Should().Be(2);
    }

    [Fact]
    public async Task Invalidate_RemovesCachedEntryAndForcesReprobe()
    {
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var sut = new UserExistenceCache(memoryCache);
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var probeCalls = 0;

        (await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(true);
        }, CancellationToken.None)).Should().BeTrue();

        (await sut.ExistsAsync(otherUserId, _ => Task.FromResult(true), CancellationToken.None)).Should().BeTrue();

        sut.Invalidate(userId);

        var afterInvalidate = await sut.ExistsAsync(userId, _ =>
        {
            probeCalls++;
            return Task.FromResult(false);
        }, CancellationToken.None);

        var otherProbeCalls = 0;
        var otherUser = await sut.ExistsAsync(otherUserId, _ =>
        {
            otherProbeCalls++;
            return Task.FromResult(false);
        }, CancellationToken.None);

        afterInvalidate.Should().BeFalse();
        probeCalls.Should().Be(2);
        otherUser.Should().BeTrue();
        otherProbeCalls.Should().Be(0);
    }
}
