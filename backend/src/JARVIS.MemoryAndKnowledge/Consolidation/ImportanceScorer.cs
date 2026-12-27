using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Consolidation;

/// <summary>
/// Phase 7.4: Calculates and manages memory importance scores with time-based decay.
/// Implements reinforcement learning: accessed memories gain importance.
/// </summary>
public sealed class ImportanceScorer
{
    private readonly ILogger<ImportanceScorer> _logger;
    
    // Decay constants
    private const double ExponentialDecayFactor = 0.1; // Per day
    private const double LinearDecayFactor = 0.05;     // Per day
    private const double ReinforcementBoost = 0.15;    // +15% on access
    
    // Importance thresholds
    private const double LowImportanceThreshold = 0.2;
    private const double MediumImportanceThreshold = 0.5;
    private const double HighImportanceThreshold = 0.8;

    public ImportanceScorer(ILogger<ImportanceScorer> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Calculate initial importance score for a new memory.
    /// </summary>
    public double CalculateInitialImportance(
        MemoryImportanceInput input,
        ImportanceWeights? weights = null)
    {
        weights ??= ImportanceWeights.Default;

        double score = 0.0;

        // Factor 1: Content quality (length, structure, entities)
        score += CalculateContentQuality(input.Content) * weights.ContentQuality;

        // Factor 2: User engagement (explicit save, starred, referenced)
        score += CalculateUserEngagement(input) * weights.UserEngagement;

        // Factor 3: Frequency (how often mentioned)
        score += CalculateFrequency(input.MentionCount) * weights.Frequency;

        // Factor 4: Recency (newer = more important initially)
        score += CalculateRecency(input.CreatedAt, DateTimeOffset.UtcNow) * weights.Recency;

        // Factor 5: Confidence (from source)
        score += input.SourceConfidence * weights.SourceConfidence;

        // Normalize to [0, 1]
        score = Math.Clamp(score, 0.0, 1.0);

        _logger.LogDebug(
            "[ImportanceScorer] Initial importance: {Score:F3} (content: {Content})",
            score, input.Content.Substring(0, Math.Min(50, input.Content.Length)));

        return score;
    }

    /// <summary>
    /// Apply time-based decay to importance score.
    /// </summary>
    public double ApplyDecay(
        double currentScore,
        DateTimeOffset lastAccessTime,
        DateTimeOffset now,
        DecayStrategy strategy = DecayStrategy.Exponential)
    {
        var daysSinceAccess = (now - lastAccessTime).TotalDays;
        
        var decayedScore = strategy switch
        {
            DecayStrategy.Exponential => ApplyExponentialDecay(currentScore, daysSinceAccess),
            DecayStrategy.Linear => ApplyLinearDecay(currentScore, daysSinceAccess),
            DecayStrategy.None => currentScore,
            _ => throw new ArgumentOutOfRangeException(nameof(strategy))
        };

        // Never decay below a minimum threshold for important memories
        if (currentScore >= HighImportanceThreshold)
        {
            decayedScore = Math.Max(decayedScore, MediumImportanceThreshold);
        }

        _logger.LogTrace(
            "[ImportanceScorer] Applied {Strategy} decay: {Current:F3} → {Decayed:F3} ({Days:F1} days)",
            strategy, currentScore, decayedScore, daysSinceAccess);

        return decayedScore;
    }

    /// <summary>
    /// Reinforce importance when memory is accessed/retrieved.
    /// </summary>
    public double ReinforceOnAccess(
        double currentScore,
        AccessContext context)
    {
        var boost = ReinforcementBoost;

        // Increase boost for explicit user actions
        if (context.IsExplicitAccess)
        {
            boost *= 1.5; // +22.5% for explicit access
        }

        // Increase boost if accessed multiple times recently
        if (context.RecentAccessCount > 1)
        {
            boost *= (1.0 + (context.RecentAccessCount - 1) * 0.1);
        }

        var reinforcedScore = Math.Min(currentScore + boost, 1.0);

        _logger.LogDebug(
            "[ImportanceScorer] Reinforced on access: {Current:F3} → {Reinforced:F3}",
            currentScore, reinforcedScore);

        return reinforcedScore;
    }

    /// <summary>
    /// Identify low-importance memories that can be pruned.
    /// </summary>
    public List<MemoryPruneCandidate> IdentifyPruneCandidates(
        List<MemoryImportanceRecord> records,
        PrunePolicy policy)
    {
        var candidates = new List<MemoryPruneCandidate>();
        var now = DateTimeOffset.UtcNow;

        foreach (var record in records)
        {
            // Apply decay to get current score
            var currentScore = ApplyDecay(
                record.ImportanceScore,
                record.LastAccessedAt,
                now,
                policy.DecayStrategy);

            // Check if below threshold
            if (currentScore < policy.PruneThreshold)
            {
                // Additional checks
                var daysSinceCreation = (now - record.CreatedAt).TotalDays;
                var daysSinceAccess = (now - record.LastAccessedAt).TotalDays;

                // Don't prune recent memories
                if (daysSinceCreation < policy.MinimumAgeDays)
                    continue;

                // Don't prune recently accessed memories
                if (daysSinceAccess < policy.MinimumIdleDays)
                    continue;

                candidates.Add(new MemoryPruneCandidate
                {
                    RecordId = record.RecordId,
                    CurrentImportance = currentScore,
                    OriginalImportance = record.ImportanceScore,
                    DaysSinceCreation = daysSinceCreation,
                    DaysSinceAccess = daysSinceAccess,
                    AccessCount = record.AccessCount,
                    PruneReason = DeterminePruneReason(currentScore, daysSinceAccess, record.AccessCount)
                });
            }
        }

        // Sort by importance (lowest first - most eligible for pruning)
        candidates = candidates.OrderBy(c => c.CurrentImportance).ToList();

        _logger.LogInformation(
            "[ImportanceScorer] Identified {Count} prune candidates from {Total} records",
            candidates.Count, records.Count);

        return candidates;
    }

    /// <summary>
    /// Classify memory by importance level.
    /// </summary>
    public ImportanceLevel ClassifyImportance(double score)
    {
        return score switch
        {
            >= HighImportanceThreshold => ImportanceLevel.High,
            >= MediumImportanceThreshold => ImportanceLevel.Medium,
            >= LowImportanceThreshold => ImportanceLevel.Low,
            _ => ImportanceLevel.VeryLow
        };
    }

    private double CalculateContentQuality(string content)
    {
        double quality = 0.0;

        // Length factor (prefer medium-length content)
        var length = content.Length;
        if (length >= 50 && length <= 500)
            quality += 0.3;
        else if (length > 500)
            quality += 0.2;
        else
            quality += 0.1;

        // Structure indicators (sentences, punctuation)
        var sentenceCount = content.Split(new[] { '.', '!', '?' }, StringSplitOptions.RemoveEmptyEntries).Length;
        if (sentenceCount >= 2 && sentenceCount <= 10)
            quality += 0.2;

        // Entity mentions (capitalized words)
        var capitalizedWords = content.Split(' ')
            .Count(w => w.Length > 0 && char.IsUpper(w[0]));
        quality += Math.Min(capitalizedWords * 0.05, 0.3);

        return Math.Clamp(quality, 0.0, 1.0);
    }

    private double CalculateUserEngagement(MemoryImportanceInput input)
    {
        double engagement = 0.0;

        if (input.IsExplicitlySaved)
            engagement += 0.5;

        if (input.IsStarred)
            engagement += 0.3;

        if (input.ReferenceCount > 0)
            engagement += Math.Min(input.ReferenceCount * 0.1, 0.4);

        return Math.Clamp(engagement, 0.0, 1.0);
    }

    private double CalculateFrequency(int mentionCount)
    {
        // Logarithmic scale: more mentions = higher importance, but diminishing returns
        if (mentionCount <= 0) return 0.0;
        
        return Math.Min(Math.Log(mentionCount + 1) / Math.Log(10), 1.0);
    }

    private double CalculateRecency(DateTimeOffset createdAt, DateTimeOffset now)
    {
        var daysOld = (now - createdAt).TotalDays;
        
        // Recency decays over 30 days
        if (daysOld < 1)
            return 1.0;
        if (daysOld < 7)
            return 0.8;
        if (daysOld < 30)
            return 0.5;
        
        return 0.2;
    }

    private double ApplyExponentialDecay(double score, double days)
    {
        // Exponential decay: score * e^(-k * days)
        return score * Math.Exp(-ExponentialDecayFactor * days);
    }

    private double ApplyLinearDecay(double score, double days)
    {
        // Linear decay: score - (k * days)
        var decayed = score - (LinearDecayFactor * days);
        return Math.Max(decayed, 0.0);
    }

    private PruneReason DeterminePruneReason(double currentScore, double daysSinceAccess, int accessCount)
    {
        if (currentScore < 0.1)
            return PruneReason.VeryLowImportance;
        
        if (daysSinceAccess > 90)
            return PruneReason.LongUnused;
        
        if (accessCount == 0)
            return PruneReason.NeverAccessed;
        
        return PruneReason.LowImportanceAndIdle;
    }
}

/// <summary>
/// Input for calculating memory importance.
/// </summary>
public sealed record MemoryImportanceInput
{
    public required string Content { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required double SourceConfidence { get; init; }
    public int MentionCount { get; init; } = 1;
    public int ReferenceCount { get; init; } = 0;
    public bool IsExplicitlySaved { get; init; } = false;
    public bool IsStarred { get; init; } = false;
}

/// <summary>
/// Weights for importance calculation factors.
/// </summary>
public sealed record ImportanceWeights
{
    public double ContentQuality { get; init; } = 0.25;
    public double UserEngagement { get; init; } = 0.30;
    public double Frequency { get; init; } = 0.20;
    public double Recency { get; init; } = 0.15;
    public double SourceConfidence { get; init; } = 0.10;

    public static ImportanceWeights Default => new();
}

/// <summary>
/// A memory record with importance tracking.
/// </summary>
public sealed record MemoryImportanceRecord
{
    public required Guid RecordId { get; init; }
    public required double ImportanceScore { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastAccessedAt { get; init; }
    public required int AccessCount { get; init; }
}

/// <summary>
/// Context for access reinforcement.
/// </summary>
public sealed record AccessContext
{
    public bool IsExplicitAccess { get; init; } = false;
    public int RecentAccessCount { get; init; } = 1;
    public DateTimeOffset AccessTime { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Policy for pruning low-importance memories.
/// </summary>
public sealed record PrunePolicy
{
    public double PruneThreshold { get; init; } = 0.2; // Default low importance threshold
    public int MinimumAgeDays { get; init; } = 7;     // Don't prune memories < 7 days old
    public int MinimumIdleDays { get; init; } = 30;   // Don't prune if accessed in last 30 days
    public DecayStrategy DecayStrategy { get; init; } = DecayStrategy.Exponential;

    public static PrunePolicy Default => new();
    
    public static PrunePolicy Aggressive => new()
    {
        PruneThreshold = 0.3,
        MinimumAgeDays = 3,
        MinimumIdleDays = 14
    };
}

/// <summary>
/// A candidate for pruning.
/// </summary>
public sealed record MemoryPruneCandidate
{
    public required Guid RecordId { get; init; }
    public required double CurrentImportance { get; init; }
    public required double OriginalImportance { get; init; }
    public required double DaysSinceCreation { get; init; }
    public required double DaysSinceAccess { get; init; }
    public required int AccessCount { get; init; }
    public required PruneReason PruneReason { get; init; }
}

public enum DecayStrategy
{
    None,
    Linear,
    Exponential
}

public enum ImportanceLevel
{
    VeryLow,
    Low,
    Medium,
    High
}

public enum PruneReason
{
    VeryLowImportance,
    LongUnused,
    NeverAccessed,
    LowImportanceAndIdle
}
