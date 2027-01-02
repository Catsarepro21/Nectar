using Nectar.WinUI.Services;
using Xunit;

namespace Nectar.WinUI.Tests;

public class WeightedLruCacheTests
{
    [Fact]
    public void EvictsLeastRecentlyUsedByCount()
    {
        var cache = new WeightedLruCache<string, string>(2, 100, StringComparer.OrdinalIgnoreCase);
        cache.Put("one", "1", 20);
        cache.Put("two", "2", 20);
        Assert.True(cache.TryGetValue("ONE", out _));
        cache.Put("three", "3", 20);
        Assert.False(cache.TryGetValue("two", out _));
        Assert.True(cache.TryGetValue("one", out _));
        Assert.Equal(2, cache.Count);
        Assert.Equal(40L, cache.Weight);
    }

    [Fact]
    public void EvictsByBytesAndDoesNotRetainOversizedValues()
    {
        var cache = new WeightedLruCache<int, string>(20, 50);
        cache.Put(1, "1", 20);
        cache.Put(2, "2", 20);
        cache.Put(3, "3", 40);
        Assert.Equal(1, cache.Count);
        cache.Put(3, "large", 51);
        Assert.Equal(0L, cache.Weight);
        Assert.False(cache.TryGetValue(3, out _));
    }

    [Fact]
    public void ReplacingKeyUpdatesWeightAndRecency()
    {
        var cache = new WeightedLruCache<int, string>(3, 50);
        cache.Put(1, "old", 10);
        cache.Put(2, "other", 10);
        cache.Put(1, "new", 35);
        Assert.True(cache.TryGetValue(1, out var value));
        Assert.Equal("new", value);
        Assert.Equal(45L, cache.Weight);
        cache.Put(3, "third", 15);
        Assert.False(cache.TryGetValue(2, out _));
        Assert.Equal(50L, cache.Weight);
    }
}
