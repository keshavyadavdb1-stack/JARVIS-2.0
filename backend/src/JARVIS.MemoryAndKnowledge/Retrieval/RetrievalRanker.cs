using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Retrieval;

/// <summary>
/// Phase 7.1: Re-ranks memory retrieval results using multiple signals.
/// Implements recency decay, entity co-occurrence, semantic similarity,
/// and diversity enforcement.
/// 
/// Ranking strategies are composable and configurable.
/// </summary>
public sealed class RetrievalRanker
{
    private readonly ILogger<RetrievalRanker> _logger;

    // Configurable weights for multi-signal fusion
    private readonly RankingWeights _defaultWeights = new()
    {
        RecencyWeight = 0.3,
        SemanticWeight = 0.4,
        EntityCooccurrenceWeight = 0.2,
        ConfidenceWeight = 0.1
    };

    public RetrievalRanker(ILogger<RetrievalRanker> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Re-rank candidates using the specified strategy.
    /// </summary>
    public List<MemoryRecord> Rerank(
        List<MemoryRecord> candidates,
        RankingStrategy strategy,
        Dictionary<string, object>? signals = null)
    {
        if (candidates.Count == 0)
        {
            return candidates;
        }

        signals ??= new Dictionary<string, object>();

        return strategy switch
        {
            RankingStrategy.Recency => RerankByRecency(candidates),
            RankingStrategy.Confidence => RerankByConfidence(candidates),
            RankingStrategy.MultiSignalFusion => RerankMultiSignal(candidates, signals, _defaultWeights),
            RankingStrategy.ContextAware => RerankContextAware(candidates, signals, _defaultWeights),
            _ => candidates // No reranking
        };
    }

    /// <summary>
    /// Simple recency-based ranking (most recent first).
    /// </summary>
    private List<MemoryRecord> RerankByRecency(List<MemoryRecord> candidates)
    {
        return candidates
            .OrderByDescending(c => c.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Confidence-based ranking (highest confidence first).
    /// </summary>
    private List<MemoryRecord> RerankByConfidence(List<MemoryRecord> candidates)
    {
        return candidates
            .OrderByDescending(c => c.Confidence)
            .ToList();
    }

    /// <summary>
    /// Multi-signal fusion: combines recency, semantic similarity, and confidence.
    /// </summary>
    private List<MemoryRecord> RerankMultiSignal(
        List<MemoryRecord> candidates,
        Dictionary<string, object> signals,
        RankingWeights weights)
    {
        var now = signals.TryGetValue("now", out var nowObj) && nowObj is DateTimeOffset nowDt
            ? nowDt
            : DateTimeOffset.UtcNow;

        var scored = candidates.Select(c => new
        {
            Record = c,
            Score = CalculateMultiSignalScore(c, now, weights)
        })
        .OrderByDescending(x => x.Score)
        .Select(x => x.Record)
        .ToList();

        _logger.LogDebug(
            "[RetrievalRanker] Multi-signal scored {Count} candidates (top score: {TopScore:F3})",
            scored.Count,
            scored.Count > 0 ? CalculateMultiSignalScore(scored[0], now, weights) : 0.0);

        return scored;
    }

    /// <summary>
    /// Context-aware ranking: boosts memories with entity co-occurrence.
    /// </summary>
    private List<MemoryRecord> RerankContextAware(
        List<MemoryRecord> candidates,
        Dictionary<string, object> signals,
        RankingWeights weights)
    {
        var now = signals.TryGetValue("now", out var nowObj) && nowObj is DateTimeOffset nowDt
            ? nowDt
            : DateTimeOffset.UtcNow;

        var recentEntities = signals.TryGetValue("recentEntities", out var entitiesObj) && entitiesObj is IEnumerable<string> entities
            ? entities.ToList()
            : new List<string>();

        var currentTopic = signals.TryGetValue("currentTopic", out var topicObj) && topicObj is string topic
            ? topic
            : "";

        var scored = candidates.Select(c => new
        {
            Record = c,
            Score = CalculateContextAwareScore(c, now, recentEntities, currentTopic, weights)
        })
        .OrderByDescending(x => x.Score)
        .Select(x => x.Record)
        .ToList();

        _logger.LogDebug(
            "[RetrievalRanker] Context-aware scored {Count} candidates with {EntityCount} entities",
            scored.Count,
            recentEntities.Count);

        return scored;
    }

    /// <summary>
    /// Calculate multi-signal score for a memory record.
    /// Combines recency decay, confidence, and base relevance.
    /// </summary>
    private double CalculateMultiSignalScore(
        MemoryRecord record,
        DateTimeOffset now,
        RankingWeights weights)
    {
        // Recency score: exponential decay (half-life = 7 days)
        var ageInDays = (now - record.CreatedAt).TotalDays;
        var recencyScore = Math.Exp(-0.1 * ageInDays); // 0.1 ≈ ln(2)/7

        // Confidence score (already 0-1)
        var confidenceScore = record.Confidence;

        // Semantic score placeholder (will be enhanced with real embeddings later)
        var semanticScore = 0.5; // Neutral for now

        // Weighted combination
        var totalScore =
            weights.RecencyWeight * recencyScore +
            weights.SemanticWeight * semanticScore +
            weights.ConfidenceWeight * confidenceScore;

        return totalScore;
    }

    /// <summary>
    /// Calculate context-aware score with entity co-occurrence boost.
    /// </summary>
    private double CalculateContextAwareScore(
        MemoryRecord record,
        DateTimeOffset now,
        List<string> recentEntities,
        string currentTopic,
        RankingWeights weights)
    {
        // Start with base multi-signal score
        var baseScore = CalculateMultiSignalScore(record, now, weights);

        // Entity co-occurrence boost
        var entityBoost = 0.0;
        if (recentEntities.Count > 0)
        {
            var matchCount = recentEntities.Count(entity =>
                record.Content.Contains(entity, StringComparison.OrdinalIgnoreCase));

            entityBoost = weights.EntityCooccurrenceWeight * (matchCount / (double)recentEntities.Count);
        }

        // Topic continuity boost
        var topicBoost = 0.0;
        if (!string.IsNullOrWhiteSpace(currentTopic) &&
            record.Content.Contains(currentTopic, StringComparison.OrdinalIgnoreCase))
        {
            topicBoost = 0.1; // Small boost for topic match
        }

        return baseScore + entityBoost + topicBoost;
    }

    /// <summary>
    /// Enforce diversity by removing near-duplicate results.
    /// Returns top-k diverse results.
    /// </summary>
    public List<MemoryRecord> EnforceDiversity(
        List<MemoryRecord> candidates,
        int maxResults,
        double similarityThreshold = 0.9)
    {
        if (candidates.Count <= maxResults)
        {
            return candidates;
        }

        var diverse = new List<MemoryRecord> { candidates[0] };

        foreach (var candidate in candidates.Skip(1))
        {
            // Check if candidate is too similar to any already-selected result
            var tooSimilar = diverse.Any(selected =>
                CalculateContentSimilarity(candidate.Content, selected.Content) > similarityThreshold);

            if (!tooSimilar)
            {
                diverse.Add(candidate);
                if (diverse.Count >= maxResults)
                {
                    break;
                }
            }
        }

        _logger.LogDebug(
            "[RetrievalRanker] Diversity enforcement: {Original} → {Diverse} results",
            candidates.Count,
            diverse.Count);

        return diverse;
    }

    /// <summary>
    /// Simple content similarity (Jaccard coefficient on words).
    /// Will be replaced with embedding cosine similarity in future.
    /// </summary>
    private double CalculateContentSimilarity(string content1, string content2)
    {
        var words1 = content1.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var words2 = content2.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

        if (words1.Count == 0 && words2.Count == 0)
        {
            return 1.0;
        }

        var intersection = words1.Intersect(words2).Count();
        var union = words1.Union(words2).Count();

        return union > 0 ? intersection / (double)union : 0.0;
    }
}

/// <summary>
/// Ranking strategy selector.
/// </summary>
public enum RankingStrategy
{
    /// <summary>No reranking (use base retrieval order)</summary>
    None,

    /// <summary>Sort by recency (most recent first)</summary>
    Recency,

    /// <summary>Sort by confidence (highest first)</summary>
    Confidence,

    /// <summary>Multi-signal fusion (recency + semantic + confidence)</summary>
    MultiSignalFusion,

    /// <summary>Context-aware (entity co-occurrence + topic continuity)</summary>
    ContextAware
}

/// <summary>
/// Configurable weights for multi-signal ranking.
/// All weights should sum to approximately 1.0 for normalized scoring.
/// </summary>
public sealed record RankingWeights
{
    public double RecencyWeight { get; init; } = 0.3;
    public double SemanticWeight { get; init; } = 0.4;
    public double EntityCooccurrenceWeight { get; init; } = 0.2;
    public double ConfidenceWeight { get; init; } = 0.1;
}
