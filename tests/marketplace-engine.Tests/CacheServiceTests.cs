#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using FluentAssertions;
using MarketplaceEngine.Infrastructure.Caching;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceEngine.Tests;

public class CacheServiceTests : IDisposable
{
    private readonly CacheService _sut = new(NullLogger<CacheService>.Instance);

    [Fact]
    public async Task GetAsync_WhenStoredTypeDiffers_ReturnsDefaultAndKeepsEntry()
    {
        await _sut.SetAsync("count", 42);

        var asLong = await _sut.GetAsync<long>("count");
        var asString = await _sut.GetAsync<string>("count");
        var asInt = await _sut.GetAsync<int>("count");

        asLong.Should().Be(0L);
        asString.Should().BeNull();
        asInt.Should().Be(42);
    }

    [Fact]
    public async Task GetAsync_WhenItemExpired_ReturnsDefault()
    {
        await _sut.SetAsync("session", "value", TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);

        var result = await _sut.GetAsync<string>("session");

        result.Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_WithWildcard_RemovesOnlyKeysWithThatPrefix()
    {
        await _sut.SetAsync("user:1", "a");
        await _sut.SetAsync("user:2", "b");
        await _sut.SetAsync("users:3", "c");
        await _sut.SetAsync("order:1", "d");

        await _sut.RemoveAsync("user:*");

        (await _sut.GetAsync<string>("user:1")).Should().BeNull();
        (await _sut.GetAsync<string>("user:2")).Should().BeNull();
        (await _sut.GetAsync<string>("users:3")).Should().Be("c");
        (await _sut.GetAsync<string>("order:1")).Should().Be("d");
    }

    [Fact]
    public async Task Dispose_StopsCleanupLoopWithoutFaultingAndIsIdempotent()
    {
        var sut = new CacheService(NullLogger<CacheService>.Instance);
        var cleanupTask = (Task)typeof(CacheService)
            .GetField("_cleanupTask", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(sut)!;

        Action dispose = () =>
        {
            sut.Dispose();
            sut.Dispose();
        };
        dispose.Should().NotThrow();

        var finished = await Task.WhenAny(cleanupTask, Task.Delay(TimeSpan.FromSeconds(5)));

        finished.Should().BeSameAs(cleanupTask);
        cleanupTask.Status.Should().Be(TaskStatus.RanToCompletion);
    }

    [Fact]
    public void Methods_AfterDispose_ThrowObjectDisposedException()
    {
        var sut = new CacheService(NullLogger<CacheService>.Instance);
        sut.Dispose();

        Action get = () => _ = sut.GetAsync<string>("key");
        Action set = () => _ = sut.SetAsync("key", "value");
        Action remove = () => _ = sut.RemoveAsync("key");
        Action clear = () => _ = sut.ClearAsync();
        Action stats = () => _ = sut.GetStatisticsAsync();

        get.Should().Throw<ObjectDisposedException>();
        set.Should().Throw<ObjectDisposedException>();
        remove.Should().Throw<ObjectDisposedException>();
        clear.Should().Throw<ObjectDisposedException>();
        stats.Should().Throw<ObjectDisposedException>();
    }

    public void Dispose() => _sut.Dispose();
}
