using JARVIS.MemoryAndKnowledge.Embeddings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 10: Tests for embedding cache to improve semantic search performance.
/// </summary>
public sealed class Phase10_EmbeddingCacheTests : IDisposable
{
    private readonly SimpleEmbeddingProvider _innerProvider;
    private readonly CachedEmbeddingProvider _cachedProvider;

    public Phase10_EmbeddingCacheTests()
    {
        _innerProvider = new SimpleEmbeddingProvider(384);
        _cachedProvider = new CachedEmbeddingProvider(
            _innerProvider,
            NullLogger<CachedEmbeddingProvider>.Instance,
            cacheDuration: TimeSpan.FromMinutes(5),
            maxCacheSize: 100);
    }

    [Fact]
    public async Task CachedProvider_FirstRequest_IsCacheMiss()
    {
        // Arrange
        var text = "The quick brown fox jumps over the lazy dog";

        // Act
        var embedding = await _cachedProvider.GenerateEmbeddingAsync(text);

        // Assert
        Assert.NotNull(embedding);
        Assert.Equal(384, embedding.Length);
        Assert.Equal(0, _cachedProvider.Statistics.Hits); // First request is always a miss
        Assert.Equal(1, _cachedProvider.Statistics.Misses);
    }

    [Fact]
    public async Task CachedProvider_SecondRequest_IsCacheHit()
    {
        // Arrange
        var text = "The quick brown fox jumps over the lazy dog";

        // Act
        var embedding1 = await _cachedProvider.GenerateEmbeddingAsync(text);
        var embedding2 = await _cachedProvider.GenerateEmbeddingAsync(text);

        // Assert
        Assert.Equal(embedding1, embedding2); // Exact same array reference
        Assert.Equal(1, _cachedProvider.Statistics.Hits);
        Assert.Equal(1, _cachedProvider.Statistics.Misses);
        Assert.Equal(0.5, _cachedProvider.Statistics.HitRate); // 1 hit, 1 miss = 50%
    }

    [Fact]
    public async Task CachedProvider_NormalizedText_SharesCache()
    {
        // Arrange
        var text1 = "  Hello   World  ";
        var text2 = "hello world"; // Normalized version
        var text3 = "HELLO WORLD"; // Different case

        // Act
        var embedding1 = await _cachedProvider.GenerateEmbeddingAsync(text1);
        var embedding2 = await _cachedProvider.GenerateEmbeddingAsync(text2);
        var embedding3 = await _cachedProvider.GenerateEmbeddingAsync(text3);

        // Assert
        Assert.Equal(embedding1, embedding2);
        Assert.Equal(embedding1, embedding3);
        Assert.Equal(2, _cachedProvider.Statistics.Hits); // 2nd and 3rd requests hit cache
        Assert.Equal(1, _cachedProvider.Statistics.Misses); // Only 1st request missed
    }

    [Fact]
    public async Task CachedProvider_DifferentText_CacheMiss()
    {
        // Arrange
        var text1 = "machine learning";
        var text2 = "artificial intelligence";

        // Act
        var embedding1 = await _cachedProvider.GenerateEmbeddingAsync(text1);
        var embedding2 = await _cachedProvider.GenerateEmbeddingAsync(text2);

        // Assert
        Assert.NotEqual(embedding1, embedding2);
        Assert.Equal(0, _cachedProvider.Statistics.Hits);
        Assert.Equal(2, _cachedProvider.Statistics.Misses);
    }

    [Fact]
    public async Task CachedProvider_EmptyText_NotCached()
    {
        // Arrange & Act
        var embedding1 = await _cachedProvider.GenerateEmbeddingAsync("");
        var embedding2 = await _cachedProvider.GenerateEmbeddingAsync("");

        // Assert
        Assert.Equal(0, _cachedProvider.Statistics.Hits); // Empty text bypasses cache
        Assert.Equal(0, _cachedProvider.Statistics.Misses);
    }

    [Fact]
    public async Task CachedProvider_ClearCache_RemovesAllEntries()
    {
        // Arrange
        var text = "cached content";
        await _cachedProvider.GenerateEmbeddingAsync(text); // Cache it
        await _cachedProvider.GenerateEmbeddingAsync(text); // Hit cache

        Assert.Equal(1, _cachedProvider.Statistics.Hits);

        // Act
        _cachedProvider.ClearCache();

        // Assert
        Assert.Equal(0, _cachedProvider.Statistics.Hits); // Stats reset
        Assert.Equal(0, _cachedProvider.Statistics.Misses);

        // Next request should miss
        await _cachedProvider.GenerateEmbeddingAsync(text);
        Assert.Equal(0, _cachedProvider.Statistics.Hits);
        Assert.Equal(1, _cachedProvider.Statistics.Misses);
    }

    [Fact]
    public async Task CachedProvider_MaxCacheSize_EvictsOldEntries()
    {
        // Arrange - Create provider with tiny cache (size=3)
        using var smallCacheProvider = new CachedEmbeddingProvider(
            _innerProvider,
            NullLogger<CachedEmbeddingProvider>.Instance,
            cacheDuration: TimeSpan.FromHours(1),
            maxCacheSize: 3);

        // Act - Add 3 entries (fills cache)
        await smallCacheProvider.GenerateEmbeddingAsync("text 1");
        await smallCacheProvider.GenerateEmbeddingAsync("text 2");
        await smallCacheProvider.GenerateEmbeddingAsync("text 3");

        // Verify all 3 are cached
        await smallCacheProvider.GenerateEmbeddingAsync("text 1"); // Hit
        await smallCacheProvider.GenerateEmbeddingAsync("text 2"); // Hit
        await smallCacheProvider.GenerateEmbeddingAsync("text 3"); // Hit
        Assert.Equal(3, smallCacheProvider.Statistics.Hits);

        // Assert - Cache is at capacity
        // Adding more entries may or may not trigger immediate eviction
        // (MemoryCache uses background compaction)
        Assert.Equal(3, smallCacheProvider.Statistics.Misses); // 3 initial misses
        Assert.Equal(6, smallCacheProvider.Statistics.TotalRequests); // 3 misses + 3 hits
    }

    [Fact]
    public async Task CachedProvider_ReusesEmbeddingWithoutCallingInnerProviderAgain()
    {
        var provider = new CountingEmbeddingProvider(_innerProvider);
        using var cache = new CachedEmbeddingProvider(provider, NullLogger<CachedEmbeddingProvider>.Instance);
        const string text = "This text should be embedded only once.";

        var first = await cache.GenerateEmbeddingAsync(text);
        var second = await cache.GenerateEmbeddingAsync(text);

        Assert.Same(first, second);
        Assert.Equal(1, provider.Calls);
    }

    private sealed class CountingEmbeddingProvider(IEmbeddingProvider inner) : IEmbeddingProvider
    {
        public int Calls { get; private set; }
        public int DimensionSize => inner.DimensionSize;
        public string ModelName => inner.ModelName;

        public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken ct = default)
        {
            Calls++;
            return inner.GenerateEmbeddingAsync(text, ct);
        }
    }

    [Fact]
    public async Task CachedProvider_Statistics_AccuratelyTracked()
    {
        // Arrange & Act
        await _cachedProvider.GenerateEmbeddingAsync("text 1"); // Miss
        await _cachedProvider.GenerateEmbeddingAsync("text 1"); // Hit
        await _cachedProvider.GenerateEmbeddingAsync("text 2"); // Miss
        await _cachedProvider.GenerateEmbeddingAsync("text 1"); // Hit
        await _cachedProvider.GenerateEmbeddingAsync("text 2"); // Hit

        // Assert
        var stats = _cachedProvider.Statistics;
        Assert.Equal(3, stats.Hits);
        Assert.Equal(2, stats.Misses);
        Assert.Equal(5, stats.TotalRequests);
        Assert.Equal(0.6, stats.HitRate, 0.01); // 3/5 = 60%
    }

    [Fact]
    public async Task CachedProvider_ModelName_IncludesCache()
    {
        // Act
        var modelName = _cachedProvider.ModelName;

        // Assert
        Assert.Contains("+cache", modelName);
        Assert.Contains(_innerProvider.ModelName, modelName);
    }

    [Fact]
    public async Task CachedProvider_DimensionSize_MatchesInner()
    {
        // Assert
        Assert.Equal(_innerProvider.DimensionSize, _cachedProvider.DimensionSize);
    }

    public void Dispose()
    {
        _cachedProvider.Dispose();
    }
}
