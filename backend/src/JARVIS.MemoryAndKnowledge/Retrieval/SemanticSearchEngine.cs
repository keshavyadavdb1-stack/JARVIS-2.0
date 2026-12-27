using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge.Embeddings;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Retrieval;

/// <summary>
/// Phase 7.1: True semantic search using embeddings.
/// Performs vector similarity search and hybrid (semantic + lexical) queries.
/// 
/// Uses existing EmbeddingRepository and IEmbeddingProvider infrastructure.
/// </summary>
public sealed class SemanticSearchEngine
{
    private readonly EmbeddingRepository _embeddingRepo;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly MemoryRepository _memoryRepo;
    private readonly ILogger<SemanticSearchEngine> _logger;

    public SemanticSearchEngine(
        EmbeddingRepository embeddingRepo,
        IEmbeddingProvider embeddingProvider,
        MemoryRepository memoryRepo,
        ILogger<SemanticSearchEngine> logger)
    {
        _embeddingRepo = embeddingRepo ?? throw new ArgumentNullException(nameof(embeddingRepo));
        _embeddingProvider = embeddingProvider ?? throw new ArgumentNullException(nameof(embeddingProvider));
        _memoryRepo = memoryRepo ?? throw new ArgumentNullException(nameof(memoryRepo));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Perform pure semantic search using vector similarity.
    /// Returns memories most semantically similar to the query,
    /// even without exact keyword matches.
    /// </summary>
    public async Task<List<MemoryRecord>> SemanticSearchAsync(
        string query,
        int topK = 10,
        float minSimilarity = 0.5f,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<MemoryRecord>();
        }

        try
        {
            // Generate query embedding
            var queryEmbedding = await _embeddingProvider.GenerateEmbeddingAsync(query, ct);

            // Find similar embeddings
            var similarRecords = await _embeddingRepo.FindSimilarAsync(
                queryEmbedding,
                topK,
                minSimilarity,
                ct);

            // Retrieve full memory records
            var results = new List<MemoryRecord>();
            foreach (var (recordId, similarity) in similarRecords)
            {
                var record = await _memoryRepo.GetByIdAsync(recordId, ct);
                if (record != null)
                {
                    results.Add(record);
                }
            }

            _logger.LogInformation(
                "[SemanticSearch] Found {Count} semantically similar results (query: '{Query}')",
                results.Count,
                query.Length > 50 ? query.Substring(0, 50) + "..." : query);

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SemanticSearch] Semantic search failed, returning empty results");
            return new List<MemoryRecord>();
        }
    }

    /// <summary>
    /// Hybrid search: combines lexical (FTS) and semantic (vector) results.
    /// Returns unified, deduplicated result set ranked by relevance.
    /// </summary>
    public async Task<List<MemoryRecord>> HybridSearchAsync(
        string query,
        int topK = 10,
        float semanticWeight = 0.6f,
        float minSimilarity = 0.5f,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new List<MemoryRecord>();
        }

        try
        {
            // Parallel: semantic search + lexical search
            var semanticTask = SemanticSearchAsync(query, topK * 2, minSimilarity, ct);
            var lexicalTask = LexicalSearchAsync(query, topK * 2, ct);

            await Task.WhenAll(semanticTask, lexicalTask);

            var semanticResults = await semanticTask;
            var lexicalResults = await lexicalTask;

            // Merge and deduplicate
            var merged = MergeResults(
                semanticResults,
                lexicalResults,
                semanticWeight,
                topK);

            _logger.LogInformation(
                "[HybridSearch] Combined {Semantic} semantic + {Lexical} lexical → {Final} hybrid results",
                semanticResults.Count,
                lexicalResults.Count,
                merged.Count);

            return merged;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[HybridSearch] Hybrid search failed, falling back to lexical only");
            return await LexicalSearchAsync(query, topK, ct);
        }
    }

    /// <summary>
    /// Pure lexical search using SQLite FTS5.
    /// Fallback when semantic search unavailable.
    /// </summary>
    private async Task<List<MemoryRecord>> LexicalSearchAsync(
        string query,
        int topK,
        CancellationToken ct)
    {
        // Use MemoryRepository's existing FTS5 search
        var ftsQuery = new Contracts.Interfaces.MemoryRetrievalQuery
        {
            Query = query,
            SensitivityCeiling = PrivacyTier.PrivacyCritical, // Max sensitivity for internal search
            CorrelationId = Contracts.Common.CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = topK
        };

        var results = await _memoryRepo.SearchAsync(ftsQuery, ct);
        return results.ToList();
    }

    /// <summary>
    /// Merge semantic and lexical results using Reciprocal Rank Fusion (RRF).
    /// RRF is robust to different result set sizes and score scales.
    /// </summary>
    private List<MemoryRecord> MergeResults(
        List<MemoryRecord> semanticResults,
        List<MemoryRecord> lexicalResults,
        float semanticWeight,
        int topK)
    {
        const int k = 60; // RRF constant

        // Score each record by RRF
        var scores = new Dictionary<Guid, double>();

        // Semantic scores
        for (int i = 0; i < semanticResults.Count; i++)
        {
            var recordId = semanticResults[i].RecordId;
            var rrfScore = semanticWeight / (k + i + 1);
            scores[recordId] = scores.GetValueOrDefault(recordId) + rrfScore;
        }

        // Lexical scores
        var lexicalWeight = 1.0f - semanticWeight;
        for (int i = 0; i < lexicalResults.Count; i++)
        {
            var recordId = lexicalResults[i].RecordId;
            var rrfScore = lexicalWeight / (k + i + 1);
            scores[recordId] = scores.GetValueOrDefault(recordId) + rrfScore;
        }

        // Merge and deduplicate
        var allRecords = semanticResults
            .Concat(lexicalResults)
            .DistinctBy(r => r.RecordId)
            .ToDictionary(r => r.RecordId);

        // Sort by RRF score and take top-K
        var merged = scores
            .OrderByDescending(kv => kv.Value)
            .Take(topK)
            .Where(kv => allRecords.ContainsKey(kv.Key))
            .Select(kv => allRecords[kv.Key])
            .ToList();

        return merged;
    }

    /// <summary>
    /// Find memories similar to a given memory record.
    /// Useful for "find related memories" feature.
    /// </summary>
    public async Task<List<MemoryRecord>> FindSimilarMemoriesAsync(
        Guid sourceRecordId,
        int topK = 5,
        float minSimilarity = 0.6f,
        CancellationToken ct = default)
    {
        try
        {
            // Get source record's embedding
            var sourceEmbedding = await _embeddingRepo.GetEmbeddingAsync(sourceRecordId, ct);
            if (sourceEmbedding == null)
            {
                _logger.LogWarning(
                    "[SemanticSearch] No embedding found for record {RecordId}",
                    sourceRecordId);
                return new List<MemoryRecord>();
            }

            // Find similar embeddings (excluding source itself)
            var similarRecords = await _embeddingRepo.FindSimilarAsync(
                sourceEmbedding,
                topK + 1, // +1 to account for source
                minSimilarity,
                ct);

            // Retrieve full records (excluding source)
            var results = new List<MemoryRecord>();
            foreach (var (recordId, similarity) in similarRecords)
            {
                if (recordId == sourceRecordId)
                {
                    continue; // Skip source record
                }

                var record = await _memoryRepo.GetByIdAsync(recordId, ct);
                if (record != null)
                {
                    results.Add(record);
                }

                if (results.Count >= topK)
                {
                    break;
                }
            }

            _logger.LogInformation(
                "[SemanticSearch] Found {Count} similar memories to {RecordId}",
                results.Count,
                sourceRecordId);

            return results;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SemanticSearch] Find similar memories failed");
            return new List<MemoryRecord>();
        }
    }
}
