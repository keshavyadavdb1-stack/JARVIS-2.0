using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Retrieval;

/// <summary>
/// Phase 7.1: Enhanced contextual retrieval with multi-signal fusion.
/// Extends base MemoryRetriever with semantic similarity, recency weighting,
/// and entity co-occurrence boosting.
/// 
/// ADR-025: Single retrieval facade with enhanced ranking.
/// </summary>
public sealed class ContextualRetriever : IMemoryRetrieve
{
    private readonly MemoryRetriever _baseRetriever;
    private readonly RetrievalRanker _ranker;
    private readonly ILogger<ContextualRetriever> _logger;

    public ContextualRetriever(
        MemoryRetriever baseRetriever,
        RetrievalRanker ranker,
        ILogger<ContextualRetriever> logger)
    {
        _baseRetriever = baseRetriever ?? throw new ArgumentNullException(nameof(baseRetriever));
        _ranker = ranker ?? throw new ArgumentNullException(nameof(ranker));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Retrieve with contextual re-ranking.
    /// First gets candidates via base retriever (working + FTS + vector),
    /// then applies multi-signal ranking for better relevance.
    /// </summary>
    public async Task<MemoryRetrievalResult> RetrieveAsync(
        MemoryRetrievalQuery query,
        CancellationToken ct = default)
    {
        // Get candidate set from base retriever (working memory + FTS5 + vector)
        var baseResult = await _baseRetriever.RetrieveAsync(query, ct);

        if (baseResult.Candidates.Count == 0)
        {
            _logger.LogDebug("[ContextualRetriever] No candidates from base retrieval");
            return baseResult;
        }

        // Build ranking signals
        var signals = new Dictionary<string, object>
        {
            ["query"] = query.Query,
            ["now"] = DateTimeOffset.UtcNow,
            ["maxResults"] = query.MaxResults
        };

        // Apply contextual re-ranking
        var rankedCandidates = _ranker.Rerank(
            baseResult.Candidates.ToList(),
            RankingStrategy.MultiSignalFusion,
            signals);

        _logger.LogInformation(
            "[ContextualRetriever] Re-ranked {Count} candidates (strategy: MultiSignalFusion)",
            rankedCandidates.Count);

        return new MemoryRetrievalResult
        {
            Candidates = rankedCandidates.Take(query.MaxResults).ToList(),
            IsPartialSource = baseResult.IsPartialSource,
            CorrelationId = query.CorrelationId
        };
    }

    /// <summary>
    /// Retrieve with explicit conversation context for enhanced relevance.
    /// Uses context to boost entity co-occurrences and related topics.
    /// </summary>
    public async Task<MemoryRetrievalResult> RetrieveContextualAsync(
        MemoryRetrievalQuery query,
        ConversationContext? context,
        CancellationToken ct = default)
    {
        // Get base candidates
        var baseResult = await _baseRetriever.RetrieveAsync(query, ct);

        if (baseResult.Candidates.Count == 0)
        {
            return baseResult;
        }

        // Build enhanced signals with conversation context
        var signals = new Dictionary<string, object>
        {
            ["query"] = query.Query,
            ["now"] = DateTimeOffset.UtcNow,
            ["maxResults"] = query.MaxResults
        };

        if (context != null)
        {
            signals["recentEntities"] = context.RecentEntities ?? Array.Empty<string>();
            signals["currentTopic"] = context.CurrentTopic ?? "";
            signals["sessionId"] = context.SessionId;
        }

        // Apply contextual ranking with entity boost
        var rankedCandidates = _ranker.Rerank(
            baseResult.Candidates.ToList(),
            RankingStrategy.ContextAware,
            signals);

        _logger.LogInformation(
            "[ContextualRetriever] Context-aware re-ranked {Count} candidates",
            rankedCandidates.Count);

        return new MemoryRetrievalResult
        {
            Candidates = rankedCandidates.Take(query.MaxResults).ToList(),
            IsPartialSource = baseResult.IsPartialSource,
            CorrelationId = query.CorrelationId
        };
    }
}

/// <summary>
/// Conversation context for enhanced retrieval.
/// Provides signals for entity co-occurrence and topic continuity.
/// </summary>
public sealed record ConversationContext
{
    public required string SessionId { get; init; }
    public string? CurrentTopic { get; init; }
    public IReadOnlyList<string>? RecentEntities { get; init; }
    public IReadOnlyList<Guid>? RecentTurnIds { get; init; }
    public DateTimeOffset? SessionStartedAt { get; init; }
}
