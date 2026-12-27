using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge.Embeddings;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Semantic vector index using real embeddings for similarity search.
/// Replaces HashedBagOfWordsVectorIndex with proper semantic search.
/// 
/// Phase 9: Real embeddings via ONNX or cloud providers.
/// Uses cosine similarity for vector comparison.
/// </summary>
public sealed class SemanticVectorIndex : IVectorMemoryIndex
{
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly ILogger<SemanticVectorIndex> _logger;
    
    // In-memory vector storage (record ID → embedding vector)
    private readonly Dictionary<Guid, float[]> _vectors = new();
    private readonly object _lock = new();

    public bool IsRegistered => true;

    public SemanticVectorIndex(
        IEmbeddingProvider embeddingProvider,
        ILogger<SemanticVectorIndex> logger)
    {
        _embeddingProvider = embeddingProvider ?? throw new ArgumentNullException(nameof(embeddingProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _logger.LogInformation(
            "[SemanticVectorIndex] Initialized with {Model} ({Dimensions}D)",
            _embeddingProvider.ModelName,
            _embeddingProvider.DimensionSize);
    }

    public void Upsert(Guid recordId, string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return;

        try
        {
            // Generate embedding asynchronously but block here (ADR-025: indexing is not on critical path)
            var embedding = _embeddingProvider.GenerateEmbeddingAsync(content).GetAwaiter().GetResult();

            lock (_lock)
            {
                _vectors[recordId] = embedding;
            }

            _logger.LogDebug(
                "[SemanticVectorIndex] Indexed record {RecordId} ({Length} chars → {Dims}D vector)",
                recordId, content.Length, embedding.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "[SemanticVectorIndex] Failed to generate embedding for record {RecordId}",
                recordId);
        }
    }

    public bool Delete(Guid recordId)
    {
        lock (_lock)
        {
            if (_vectors.Remove(recordId))
            {
                _logger.LogDebug(
                    "[SemanticVectorIndex] Removed vector for record {RecordId}",
                    recordId);
                return true;
            }
            return false;
        }
    }

    public IReadOnlyList<(Guid RecordId, double Score)> Search(string query, int maxResults)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<(Guid, double)>();

        try
        {
            // Generate query embedding
            var queryEmbedding = _embeddingProvider.GenerateEmbeddingAsync(query).GetAwaiter().GetResult();

            // Calculate cosine similarity for all vectors
            var similarities = new List<(Guid RecordId, double Score)>();

            lock (_lock)
            {
                foreach (var (recordId, vector) in _vectors)
                {
                    var similarity = VectorSimilarity.CosineSimilarity(queryEmbedding, vector);
                    similarities.Add((recordId, similarity));
                }
            }

            // Sort by similarity (highest first) and take top N
            var results = similarities
                .OrderByDescending(x => x.Score)
                .Take(maxResults)
                .ToList();

            _logger.LogDebug(
                "[SemanticVectorIndex] Search for '{Query}' returned {Count} results (top similarity: {TopScore:F3})",
                query.Length > 50 ? query.Substring(0, 50) + "..." : query,
                results.Count,
                similarities.Count > 0 ? similarities.Max(x => x.Score) : 0f);

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[SemanticVectorIndex] Search failed for query: {Query}",
                query);
            return Array.Empty<(Guid, double)>();
        }
    }

    public bool Contains(Guid recordId)
    {
        lock (_lock)
        {
            return _vectors.ContainsKey(recordId);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            var count = _vectors.Count;
            _vectors.Clear();
            _logger.LogInformation(
                "[SemanticVectorIndex] Cleared {Count} vectors",
                count);
        }
    }

    /// <summary>
    /// Get statistics about the index.
    /// </summary>
    public VectorIndexStats GetStats()
    {
        lock (_lock)
        {
            return new VectorIndexStats
            {
                TotalVectors = _vectors.Count,
                DimensionSize = _embeddingProvider.DimensionSize,
                ModelName = _embeddingProvider.ModelName,
                MemoryUsageBytes = _vectors.Count * _embeddingProvider.DimensionSize * sizeof(float)
            };
        }
    }
}

/// <summary>
/// Statistics about the vector index.
/// </summary>
public sealed class VectorIndexStats
{
    public int TotalVectors { get; init; }
    public int DimensionSize { get; init; }
    public string ModelName { get; init; } = string.Empty;
    public long MemoryUsageBytes { get; init; }

    public string MemoryUsageMB => $"{MemoryUsageBytes / (1024.0 * 1024.0):F2} MB";
}
