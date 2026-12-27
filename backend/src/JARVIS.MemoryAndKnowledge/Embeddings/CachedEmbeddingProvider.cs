using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

namespace JARVIS.MemoryAndKnowledge.Embeddings;

/// <summary>
/// Phase 10: Caching wrapper for embedding provider to avoid recomputation.
/// 
/// Caches embeddings in-memory with configurable TTL and size limit.
/// Uses stable content hash as cache key (SHA256 of normalized text).
/// 
/// Performance impact:
/// - Cache hit: ~0.1ms (memory lookup)
/// - Cache miss: ~50ms (ONNX inference) + cache write
/// - Memory usage: ~1.5KB per cached embedding (384D float[])
/// 
/// Cache eviction:
/// - LRU (Least Recently Used) when size limit reached
/// - Time-based expiration (default: 1 hour)
/// - Manual invalidation via ClearCache()
/// </summary>
public sealed class CachedEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly IEmbeddingProvider _innerProvider;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CachedEmbeddingProvider> _logger;
    private readonly TimeSpan _cacheDuration;
    private long _cacheHits;
    private long _cacheMisses;

    public int DimensionSize => _innerProvider.DimensionSize;
    public string ModelName => _innerProvider.ModelName + "+cache";

    /// <summary>
    /// Cache statistics for monitoring and diagnostics.
    /// </summary>
    public CacheStatistics Statistics => new()
    {
        Hits = Interlocked.Read(ref _cacheHits),
        Misses = Interlocked.Read(ref _cacheMisses),
        HitRate = CalculateHitRate()
    };

    public CachedEmbeddingProvider(
        IEmbeddingProvider innerProvider,
        ILogger<CachedEmbeddingProvider> logger,
        TimeSpan? cacheDuration = null,
        int maxCacheSize = 10000)
    {
        _innerProvider = innerProvider;
        _logger = logger;
        _cacheDuration = cacheDuration ?? TimeSpan.FromHours(1);

        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = maxCacheSize, // Number of entries
            CompactionPercentage = 0.25 // Evict 25% when limit reached
        });

        _logger.LogInformation(
            "Initialized embedding cache with TTL={TTL}, MaxSize={MaxSize}",
            _cacheDuration, maxCacheSize);
    }

    public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            // Don't cache empty text
            return await _innerProvider.GenerateEmbeddingAsync(text, ct);
        }

        // Generate stable cache key from normalized text
        var cacheKey = GenerateCacheKey(text);

        // Try cache first
        if (_cache.TryGetValue<float[]>(cacheKey, out var cachedEmbedding))
        {
            Interlocked.Increment(ref _cacheHits);
            _logger.LogTrace("Embedding cache hit for key: {Key}", cacheKey);
            return cachedEmbedding!;
        }

        // Cache miss - generate embedding
        Interlocked.Increment(ref _cacheMisses);
        _logger.LogTrace("Embedding cache miss for key: {Key}", cacheKey);

        var embedding = await _innerProvider.GenerateEmbeddingAsync(text, ct);

        // Store in cache with size=1 for SizeLimit enforcement
        var cacheOptions = new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = _cacheDuration,
            Size = 1, // Each entry counts as 1 toward SizeLimit
            Priority = CacheItemPriority.Normal
        };

        _cache.Set(cacheKey, embedding, cacheOptions);
        _logger.LogTrace("Cached embedding for key: {Key}", cacheKey);

        return embedding;
    }

    /// <summary>
    /// Generate stable cache key from text content.
    /// Uses SHA256 hash of normalized (lowercase, trimmed) text.
    /// </summary>
    private static string GenerateCacheKey(string text)
    {
        // Normalize text: lowercase, trim, collapse whitespace
        var normalized = text.ToLowerInvariant().Trim();
        normalized = System.Text.RegularExpressions.Regex.Replace(normalized, @"\s+", " ");

        // Hash to fixed-length key
        var bytes = Encoding.UTF8.GetBytes(normalized);
        var hashBytes = SHA256.HashData(bytes);
        return Convert.ToBase64String(hashBytes);
    }

    /// <summary>
    /// Clear all cached embeddings.
    /// </summary>
    public void ClearCache()
    {
        if (_cache is MemoryCache memCache)
        {
            memCache.Compact(1.0); // Remove 100% of entries
        }
        
        Interlocked.Exchange(ref _cacheHits, 0);
        Interlocked.Exchange(ref _cacheMisses, 0);
        
        _logger.LogInformation("Embedding cache cleared");
    }

    private double CalculateHitRate()
    {
        var hits = Interlocked.Read(ref _cacheHits);
        var misses = Interlocked.Read(ref _cacheMisses);
        var total = hits + misses;
        
        return total > 0 ? (double)hits / total : 0.0;
    }

    public void Dispose()
    {
        _cache.Dispose();
        
        if (_innerProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }

        _logger.LogInformation(
            "Disposed embedding cache. Final stats: Hits={Hits}, Misses={Misses}, HitRate={HitRate:P0}",
            _cacheHits, _cacheMisses, CalculateHitRate());
    }
}

/// <summary>
/// Cache performance statistics.
/// </summary>
public sealed record CacheStatistics
{
    public long Hits { get; init; }
    public long Misses { get; init; }
    public double HitRate { get; init; }
    public long TotalRequests => Hits + Misses;
}
