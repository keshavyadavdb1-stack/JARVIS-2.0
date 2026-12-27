using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Consolidation;

/// <summary>
/// Phase 7.4: Orchestrates the full memory consolidation pipeline.
/// Coordinates deduplication, summarization, importance scoring, and pruning.
/// </summary>
public sealed class ConsolidationOrchestrator
{
    private readonly MemoryConsolidator _consolidator;
    private readonly MemorySummarizer _summarizer;
    private readonly ImportanceScorer _scorer;
    private readonly ILogger<ConsolidationOrchestrator> _logger;
    private readonly MemoryRepository? _repository;
    private readonly Security.IMemoryEncryption? _encryption;

    public ConsolidationOrchestrator(
        MemoryConsolidator consolidator,
        MemorySummarizer summarizer,
        ImportanceScorer scorer,
        ILogger<ConsolidationOrchestrator> logger,
        MemoryRepository? repository = null,
        Security.IMemoryEncryption? encryption = null)
    {
        _consolidator = consolidator ?? throw new ArgumentNullException(nameof(consolidator));
        _summarizer = summarizer ?? throw new ArgumentNullException(nameof(summarizer));
        _scorer = scorer ?? throw new ArgumentNullException(nameof(scorer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _repository = repository;
        _encryption = encryption;
    }

    /// <summary>
    /// Run full consolidation pipeline on a set of memories.
    /// </summary>
    public async Task<ConsolidationResult> ConsolidateAsync(
        ConsolidationRequest request,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "[ConsolidationOrchestrator] Starting consolidation: {MemoryCount} memories, mode: {Mode}",
            request.Memories.Count, request.Mode);

        var result = new ConsolidationResult
        {
            OriginalCount = request.Memories.Count,
            StartTime = DateTimeOffset.UtcNow
        };

        try
        {
            // Step 1: Detect and merge duplicates
            if (request.Mode.HasFlag(ConsolidationMode.Deduplication))
            {
                result.DuplicatesRemoved = await DeduplicateMemoriesAsync(request, ct);
            }

            // Step 2: Generate summaries
            if (request.Mode.HasFlag(ConsolidationMode.Summarization))
            {
                result.SummariesCreated = await GenerateSummariesAsync(request, ct);
            }

            // Step 3: Update importance scores with decay
            if (request.Mode.HasFlag(ConsolidationMode.ImportanceUpdate))
            {
                result.ImportanceScoresUpdated = await UpdateImportanceScoresAsync(request, ct);
            }

            // Step 4: Prune low-importance memories
            if (request.Mode.HasFlag(ConsolidationMode.Pruning))
            {
                result.MemoriesPruned = await PruneLowImportanceAsync(request, ct);
            }

            result.Success = true;
            result.FinalCount = request.Memories.Count;
            result.EndTime = DateTimeOffset.UtcNow;
            result.Duration = result.EndTime - result.StartTime;

            _logger.LogInformation(
                "[ConsolidationOrchestrator] Consolidation complete: {Original} → {Final} memories " +
                "({Duplicates} duplicates, {Pruned} pruned, {Summaries} summaries, duration: {Duration:F2}s)",
                result.OriginalCount, result.FinalCount, result.DuplicatesRemoved,
                result.MemoriesPruned, result.SummariesCreated, result.Duration.TotalSeconds);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[ConsolidationOrchestrator] Consolidation failed: {Message}",
                ex.Message);

            result.Success = false;
            result.ErrorMessage = ex.Message;
            result.EndTime = DateTimeOffset.UtcNow;
            result.Duration = result.EndTime - result.StartTime;

            return result;
        }
    }

    /// <summary>
    /// Run consolidation on old memories (scheduled maintenance).
    /// </summary>
    public async Task<ConsolidationResult> RunScheduledConsolidationAsync(
        ScheduledConsolidationOptions options,
        CancellationToken ct = default)
    {
        var start = DateTimeOffset.UtcNow;
        if (_repository is null)
            return new ConsolidationResult
            {
                OriginalCount = 0, StartTime = start, EndTime = start,
                ErrorMessage = "Memory repository is unavailable."
            };

        var records = await _repository.GetMaintenanceBatchAsync(
            start.AddDays(-Math.Max(0, options.AgeThresholdDays)), 100, ct);
        var seen = new HashSet<(JARVIS.Contracts.Interfaces.MemoryRecordType Type, string Content)>();
        int duplicateCandidates = 0;
        int skipped = 0;
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = _encryption?.DecryptIfNeeded(record.Content) ?? record.Content;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                skipped++;
                continue;
            }

            if (options.RunDeduplication && !seen.Add((record.RecordType, text.Trim())))
                duplicateCandidates++;
        }

        var end = DateTimeOffset.UtcNow;
        return new ConsolidationResult
        {
            OriginalCount = records.Count,
            FinalCount = records.Count,
            DuplicateCandidates = duplicateCandidates,
            RecordsSkipped = skipped,
            StartTime = start,
            EndTime = end,
            Duration = end - start,
            Success = true
        };
    }

    private async Task<int> DeduplicateMemoriesAsync(
        ConsolidationRequest request,
        CancellationToken ct)
    {
        var candidates = request.Memories.Select(m => new ConsolidationCandidate
        {
            RecordId = m.RecordId,
            Content = m.Content,
            Confidence = m.Confidence,
            ImportanceScore = m.ImportanceScore,
            CreatedAt = m.CreatedAt,
            LastAccessedAt = m.LastAccessedAt
        }).ToList();

        var duplicateGroups = _consolidator.DetectDuplicates(
            candidates,
            request.Options?.ConsolidationOptions);

        int duplicatesRemoved = 0;

        foreach (var group in duplicateGroups)
        {
            var consolidated = _consolidator.MergeDuplicates(
                group,
                request.Options?.MergeStrategy ?? MergeStrategy.KeepMostRecent);

            // Remove duplicates from request.Memories (keep one representative)
            var toRemove = group.Members.Skip(1).Select(m => m.RecordId).ToHashSet();
            request.Memories.RemoveAll(m => toRemove.Contains(m.RecordId));
            
            duplicatesRemoved += group.Members.Count - 1;

            _logger.LogDebug(
                "[ConsolidationOrchestrator] Merged duplicate group: {Count} → 1",
                group.Members.Count);
        }

        await Task.CompletedTask; // Placeholder for async operation
        return duplicatesRemoved;
    }

    private async Task<int> GenerateSummariesAsync(
        ConsolidationRequest request,
        CancellationToken ct)
    {
        int summariesCreated = 0;

        // Group memories by conversation thread (if available)
        var threadGroups = request.Memories
            .Where(m => !string.IsNullOrEmpty(m.ThreadId))
            .GroupBy(m => m.ThreadId)
            .ToList();

        foreach (var threadGroup in threadGroups)
        {
            var messages = threadGroup.Select(m => m.Content).ToList();
            var summary = _summarizer.SummarizeThread(messages);

            // Store summary (in production, this would save to repository)
            request.Summaries.Add(summary);
            summariesCreated++;

            _logger.LogDebug(
                "[ConsolidationOrchestrator] Created thread summary: {Messages} messages → {CompressionRatio:F2} compression",
                messages.Count, summary.CompressionRatio);
        }

        // Create topic-level summaries if we have multiple threads
        if (threadGroups.Count > 1)
        {
            var topicSummary = _summarizer.SummarizeTopic(
                request.Summaries,
                "Consolidated Topic",
                new SummarizationContext());

            request.Summaries.Add(topicSummary);
            summariesCreated++;
        }

        await Task.CompletedTask;
        return summariesCreated;
    }

    private async Task<int> UpdateImportanceScoresAsync(
        ConsolidationRequest request,
        CancellationToken ct)
    {
        int scoresUpdated = 0;
        var now = DateTimeOffset.UtcNow;
        var decayStrategy = request.Options?.DecayStrategy ?? DecayStrategy.Exponential;

        foreach (var memory in request.Memories)
        {
            var decayedScore = _scorer.ApplyDecay(
                memory.ImportanceScore,
                memory.LastAccessedAt,
                now,
                decayStrategy);

            if (Math.Abs(decayedScore - memory.ImportanceScore) > 0.01)
            {
                memory.ImportanceScore = decayedScore;
                scoresUpdated++;
            }
        }

        _logger.LogDebug(
            "[ConsolidationOrchestrator] Updated {Count} importance scores with {Strategy} decay",
            scoresUpdated, decayStrategy);

        await Task.CompletedTask;
        return scoresUpdated;
    }

    private async Task<int> PruneLowImportanceAsync(
        ConsolidationRequest request,
        CancellationToken ct)
    {
        var importanceRecords = request.Memories.Select(m => new MemoryImportanceRecord
        {
            RecordId = m.RecordId,
            ImportanceScore = m.ImportanceScore,
            CreatedAt = m.CreatedAt,
            LastAccessedAt = m.LastAccessedAt,
            AccessCount = m.AccessCount
        }).ToList();

        var prunePolicy = request.Options?.PrunePolicy ?? PrunePolicy.Default;
        var candidates = _scorer.IdentifyPruneCandidates(importanceRecords, prunePolicy);

        // Remove prune candidates from request.Memories
        var toPrune = candidates.Select(c => c.RecordId).ToHashSet();
        int pruned = request.Memories.RemoveAll(m => toPrune.Contains(m.RecordId));

        _logger.LogInformation(
            "[ConsolidationOrchestrator] Pruned {Count} low-importance memories (threshold: {Threshold:F2})",
            pruned, prunePolicy.PruneThreshold);

        await Task.CompletedTask;
        return pruned;
    }
}

/// <summary>
/// Request for memory consolidation.
/// </summary>
public sealed class ConsolidationRequest
{
    public required List<ConsolidationMemoryInput> Memories { get; init; }
    public required ConsolidationMode Mode { get; init; }
    public ConsolidationRequestOptions? Options { get; init; }
    public List<MemorySummary> Summaries { get; init; } = new();
}

/// <summary>
/// Input memory for consolidation.
/// </summary>
public sealed class ConsolidationMemoryInput
{
    public required Guid RecordId { get; init; }
    public required string Content { get; init; }
    public required double Confidence { get; init; }
    public required double ImportanceScore { get; set; } // Mutable for updates
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastAccessedAt { get; init; }
    public required int AccessCount { get; init; }
    public string? ThreadId { get; init; }
}

/// <summary>
/// Options for consolidation request.
/// </summary>
public sealed record ConsolidationRequestOptions
{
    public ConsolidationOptions? ConsolidationOptions { get; init; }
    public MergeStrategy MergeStrategy { get; init; } = MergeStrategy.KeepMostRecent;
    public DecayStrategy DecayStrategy { get; init; } = DecayStrategy.Exponential;
    public PrunePolicy? PrunePolicy { get; init; }
}

/// <summary>
/// Options for scheduled consolidation.
/// </summary>
public sealed record ScheduledConsolidationOptions
{
    public int AgeThresholdDays { get; init; } = 30; // Consolidate memories older than 30 days
    public PrunePolicy PrunePolicy { get; init; } = PrunePolicy.Default;
    public DecayStrategy DecayStrategy { get; init; } = DecayStrategy.Exponential;
    public bool RunDeduplication { get; init; } = true;
    public bool RunSummarization { get; init; } = true;
    public bool RunPruning { get; init; } = true;
}

/// <summary>
/// Result of consolidation operation.
/// </summary>
public sealed class ConsolidationResult
{
    public required int OriginalCount { get; init; }
    public int FinalCount { get; set; }
    public int DuplicatesRemoved { get; set; }
    public int DuplicateCandidates { get; init; }
    public int RecordsSkipped { get; init; }
    public int MemoriesPruned { get; set; }
    public int SummariesCreated { get; set; }
    public int ImportanceScoresUpdated { get; set; }
    public required DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
}

[Flags]
public enum ConsolidationMode
{
    None = 0,
    Deduplication = 1 << 0,
    Summarization = 1 << 1,
    ImportanceUpdate = 1 << 2,
    Pruning = 1 << 3,
    Full = Deduplication | Summarization | ImportanceUpdate | Pruning
}
