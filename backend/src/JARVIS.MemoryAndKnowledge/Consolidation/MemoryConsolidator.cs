using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Consolidation;

/// <summary>
/// Phase 7.4: Detects and merges duplicate or highly similar memories.
/// Uses semantic similarity, content hashing, and temporal proximity.
/// </summary>
public sealed class MemoryConsolidator
{
    private readonly ILogger<MemoryConsolidator> _logger;
    private const double SemanticSimilarityThreshold = 0.85; // 85% similarity = duplicate
    private const int TemporalProximitySeconds = 300; // 5 minutes

    public MemoryConsolidator(ILogger<MemoryConsolidator> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Detect duplicate memories using multiple strategies.
    /// </summary>
    public List<DuplicateGroup> DetectDuplicates(
        List<ConsolidationCandidate> candidates,
        ConsolidationOptions? options = null)
    {
        options ??= ConsolidationOptions.Default;
        var duplicateGroups = new List<DuplicateGroup>();

        // Strategy 1: Exact content hash duplicates
        var exactDuplicates = FindExactDuplicates(candidates);
        duplicateGroups.AddRange(exactDuplicates);

        // Strategy 2: Semantic similarity duplicates
        var semanticDuplicates = FindSemanticDuplicates(
            candidates,
            options.SemanticSimilarityThreshold);
        duplicateGroups.AddRange(semanticDuplicates);

        // Remove overlapping groups (prefer exact matches)
        duplicateGroups = DeduplicateGroups(duplicateGroups);

        _logger.LogInformation(
            "[MemoryConsolidator] Detected {GroupCount} duplicate groups from {CandidateCount} candidates",
            duplicateGroups.Count, candidates.Count);

        return duplicateGroups;
    }

    /// <summary>
    /// Merge duplicate memories into a single consolidated record.
    /// </summary>
    public ConsolidatedMemory MergeDuplicates(
        DuplicateGroup group,
        MergeStrategy strategy = MergeStrategy.KeepMostRecent)
    {
        if (group.Members.Count == 0)
            throw new ArgumentException("Cannot merge empty duplicate group", nameof(group));

        if (group.Members.Count == 1)
        {
            // Single member - no merge needed
            var single = group.Members[0];
            return new ConsolidatedMemory
            {
                RecordId = single.RecordId,
                Content = single.Content,
                Confidence = single.Confidence,
                ImportanceScore = single.ImportanceScore,
                CreatedAt = single.CreatedAt,
                LastAccessedAt = single.LastAccessedAt,
                SourceRecordIds = new List<Guid> { single.RecordId },
                MergeStrategy = strategy
            };
        }

        // Apply merge strategy
        var consolidated = strategy switch
        {
            MergeStrategy.KeepMostRecent => MergeKeepMostRecent(group),
            MergeStrategy.KeepHighestImportance => MergeKeepHighestImportance(group),
            MergeStrategy.CombineMetadata => MergeCombineMetadata(group),
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };

        _logger.LogDebug(
            "[MemoryConsolidator] Merged {Count} duplicates using {Strategy} strategy",
            group.Members.Count, strategy);

        return consolidated;
    }

    private List<DuplicateGroup> FindExactDuplicates(List<ConsolidationCandidate> candidates)
    {
        var groups = new List<DuplicateGroup>();
        var contentHashMap = new Dictionary<string, List<ConsolidationCandidate>>();

        foreach (var candidate in candidates)
        {
            var hash = ComputeContentHash(candidate.Content);
            if (!contentHashMap.ContainsKey(hash))
            {
                contentHashMap[hash] = new List<ConsolidationCandidate>();
            }
            contentHashMap[hash].Add(candidate);
        }

        // Extract groups with 2+ members
        foreach (var (hash, members) in contentHashMap)
        {
            if (members.Count >= 2)
            {
                groups.Add(new DuplicateGroup
                {
                    Members = members,
                    SimilarityScore = 1.0, // Exact match
                    DetectionMethod = DuplicateDetectionMethod.ExactHash
                });
            }
        }

        return groups;
    }

    private List<DuplicateGroup> FindSemanticDuplicates(
        List<ConsolidationCandidate> candidates,
        double threshold)
    {
        var groups = new List<DuplicateGroup>();
        var processed = new HashSet<Guid>();

        for (int i = 0; i < candidates.Count; i++)
        {
            if (processed.Contains(candidates[i].RecordId))
                continue;

            var group = new List<ConsolidationCandidate> { candidates[i] };
            processed.Add(candidates[i].RecordId);

            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (processed.Contains(candidates[j].RecordId))
                    continue;

                var similarity = CalculateSemanticSimilarity(
                    candidates[i].Content,
                    candidates[j].Content);

                if (similarity >= threshold)
                {
                    // Check temporal proximity for additional confidence
                    var temporalProximity = CalculateTemporalProximity(
                        candidates[i].CreatedAt,
                        candidates[j].CreatedAt);

                    if (temporalProximity > 0.5) // Within reasonable time window
                    {
                        group.Add(candidates[j]);
                        processed.Add(candidates[j].RecordId);
                    }
                }
            }

            if (group.Count >= 2)
            {
                var avgSimilarity = group.Count == 2
                    ? CalculateSemanticSimilarity(group[0].Content, group[1].Content)
                    : CalculateGroupAverageSimilarity(group);

                groups.Add(new DuplicateGroup
                {
                    Members = group,
                    SimilarityScore = avgSimilarity,
                    DetectionMethod = DuplicateDetectionMethod.SemanticSimilarity
                });
            }
        }

        return groups;
    }

    private ConsolidatedMemory MergeKeepMostRecent(DuplicateGroup group)
    {
        var mostRecent = group.Members.OrderByDescending(m => m.CreatedAt).First();
        
        return new ConsolidatedMemory
        {
            RecordId = mostRecent.RecordId,
            Content = mostRecent.Content,
            Confidence = mostRecent.Confidence,
            ImportanceScore = group.Members.Max(m => m.ImportanceScore),
            CreatedAt = group.Members.Min(m => m.CreatedAt), // Preserve earliest mention
            LastAccessedAt = group.Members.Max(m => m.LastAccessedAt),
            SourceRecordIds = group.Members.Select(m => m.RecordId).ToList(),
            MergeStrategy = MergeStrategy.KeepMostRecent
        };
    }

    private ConsolidatedMemory MergeKeepHighestImportance(DuplicateGroup group)
    {
        var mostImportant = group.Members.OrderByDescending(m => m.ImportanceScore).First();
        
        return new ConsolidatedMemory
        {
            RecordId = mostImportant.RecordId,
            Content = mostImportant.Content,
            Confidence = group.Members.Max(m => m.Confidence),
            ImportanceScore = mostImportant.ImportanceScore,
            CreatedAt = group.Members.Min(m => m.CreatedAt),
            LastAccessedAt = group.Members.Max(m => m.LastAccessedAt),
            SourceRecordIds = group.Members.Select(m => m.RecordId).ToList(),
            MergeStrategy = MergeStrategy.KeepHighestImportance
        };
    }

    private ConsolidatedMemory MergeCombineMetadata(DuplicateGroup group)
    {
        // Use most recent content but combine all metadata
        var mostRecent = group.Members.OrderByDescending(m => m.CreatedAt).First();
        
        return new ConsolidatedMemory
        {
            RecordId = mostRecent.RecordId,
            Content = mostRecent.Content,
            Confidence = group.Members.Average(m => m.Confidence),
            ImportanceScore = group.Members.Average(m => m.ImportanceScore),
            CreatedAt = group.Members.Min(m => m.CreatedAt),
            LastAccessedAt = group.Members.Max(m => m.LastAccessedAt),
            SourceRecordIds = group.Members.Select(m => m.RecordId).ToList(),
            MergeStrategy = MergeStrategy.CombineMetadata,
            MergeCount = group.Members.Count
        };
    }

    private List<DuplicateGroup> DeduplicateGroups(List<DuplicateGroup> groups)
    {
        // Remove overlapping groups - prefer exact matches over semantic matches
        var result = new List<DuplicateGroup>();
        var processedRecords = new HashSet<Guid>();

        // Process exact matches first
        foreach (var group in groups.Where(g => g.DetectionMethod == DuplicateDetectionMethod.ExactHash))
        {
            var newMembers = group.Members.Where(m => !processedRecords.Contains(m.RecordId)).ToList();
            if (newMembers.Count >= 2)
            {
                result.Add(new DuplicateGroup
                {
                    Members = newMembers,
                    SimilarityScore = group.SimilarityScore,
                    DetectionMethod = group.DetectionMethod
                });
                foreach (var member in newMembers)
                {
                    processedRecords.Add(member.RecordId);
                }
            }
        }

        // Then process semantic matches
        foreach (var group in groups.Where(g => g.DetectionMethod == DuplicateDetectionMethod.SemanticSimilarity))
        {
            var newMembers = group.Members.Where(m => !processedRecords.Contains(m.RecordId)).ToList();
            if (newMembers.Count >= 2)
            {
                result.Add(new DuplicateGroup
                {
                    Members = newMembers,
                    SimilarityScore = group.SimilarityScore,
                    DetectionMethod = group.DetectionMethod
                });
                foreach (var member in newMembers)
                {
                    processedRecords.Add(member.RecordId);
                }
            }
        }

        return result;
    }

    private string ComputeContentHash(string content)
    {
        // Normalize and hash content
        var normalized = content.Trim().ToLowerInvariant();
        using var sha256 = System.Security.Cryptography.SHA256.Create();
        var hashBytes = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(normalized));
        return Convert.ToBase64String(hashBytes);
    }

    private double CalculateSemanticSimilarity(string content1, string content2)
    {
        // Simplified semantic similarity using token overlap (Jaccard similarity)
        // In production, this would use embeddings from Phase 6
        
        var tokens1 = TokenizeContent(content1);
        var tokens2 = TokenizeContent(content2);

        if (tokens1.Count == 0 || tokens2.Count == 0)
            return 0.0;

        var intersection = tokens1.Intersect(tokens2).Count();
        var union = tokens1.Union(tokens2).Count();

        return union > 0 ? (double)intersection / union : 0.0;
    }

    private double CalculateTemporalProximity(DateTimeOffset time1, DateTimeOffset time2)
    {
        var timeDiff = Math.Abs((time1 - time2).TotalSeconds);
        
        // Exponential decay: closer in time = higher score
        if (timeDiff < TemporalProximitySeconds)
            return 1.0 - (timeDiff / TemporalProximitySeconds);
        
        return 0.0;
    }

    private double CalculateGroupAverageSimilarity(List<ConsolidationCandidate> group)
    {
        var similarities = new List<double>();
        
        for (int i = 0; i < group.Count; i++)
        {
            for (int j = i + 1; j < group.Count; j++)
            {
                similarities.Add(CalculateSemanticSimilarity(
                    group[i].Content, group[j].Content));
            }
        }

        return similarities.Any() ? similarities.Average() : 0.0;
    }

    private HashSet<string> TokenizeContent(string content)
    {
        // Simple tokenization: lowercase, split on whitespace/punctuation
        var tokens = content.ToLowerInvariant()
            .Split(new[] { ' ', ',', '.', '!', '?', ';', ':', '\n', '\r', '\t' },
                   StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 2) // Filter short tokens
            .ToHashSet();

        return tokens;
    }
}

/// <summary>
/// A memory candidate for consolidation analysis.
/// </summary>
public sealed class ConsolidationCandidate
{
    public required Guid RecordId { get; init; }
    public required string Content { get; init; }
    public required double Confidence { get; init; }
    public required double ImportanceScore { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastAccessedAt { get; init; }
}

/// <summary>
/// A group of duplicate memories.
/// </summary>
public sealed class DuplicateGroup
{
    public required List<ConsolidationCandidate> Members { get; init; }
    public required double SimilarityScore { get; init; }
    public required DuplicateDetectionMethod DetectionMethod { get; init; }
}

/// <summary>
/// Result of merging duplicate memories.
/// </summary>
public sealed class ConsolidatedMemory
{
    public required Guid RecordId { get; init; }
    public required string Content { get; init; }
    public required double Confidence { get; init; }
    public required double ImportanceScore { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastAccessedAt { get; init; }
    public required List<Guid> SourceRecordIds { get; init; }
    public required MergeStrategy MergeStrategy { get; init; }
    public int MergeCount { get; init; } = 1;
}

/// <summary>
/// Options for memory consolidation.
/// </summary>
public sealed record ConsolidationOptions
{
    public double SemanticSimilarityThreshold { get; init; } = 0.85;
    public int TemporalProximitySeconds { get; init; } = 300;
    public bool EnableExactMatching { get; init; } = true;
    public bool EnableSemanticMatching { get; init; } = true;

    public static ConsolidationOptions Default => new();
}

public enum DuplicateDetectionMethod
{
    ExactHash,
    SemanticSimilarity,
    TemporalProximity
}

public enum MergeStrategy
{
    /// <summary>Keep the most recently created memory</summary>
    KeepMostRecent,
    
    /// <summary>Keep the memory with highest importance score</summary>
    KeepHighestImportance,
    
    /// <summary>Combine metadata from all duplicates</summary>
    CombineMetadata
}
