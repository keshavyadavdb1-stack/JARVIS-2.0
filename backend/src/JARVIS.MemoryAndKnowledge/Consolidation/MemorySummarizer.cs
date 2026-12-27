using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Consolidation;

/// <summary>
/// Phase 7.4: Creates multi-level summaries of memories.
/// Supports message-level, thread-level, and topic-level summarization.
/// </summary>
public sealed class MemorySummarizer
{
    private readonly ILogger<MemorySummarizer> _logger;
    private const int MaxChunkSize = 10; // Messages per chunk for large conversations

    public MemorySummarizer(ILogger<MemorySummarizer> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Summarize a single message into key points.
    /// </summary>
    public MemorySummary SummarizeMessage(
        string messageContent,
        SummarizationContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(messageContent))
        {
            return MemorySummary.Empty;
        }

        context ??= new SummarizationContext();

        // Extract key information
        var keyPoints = ExtractKeyPoints(messageContent);
        var entities = ExtractMentionedEntities(messageContent);
        var topics = ExtractTopics(messageContent);

        var summary = new MemorySummary
        {
            Level = SummaryLevel.Message,
            Content = GenerateMessageSummary(messageContent, keyPoints),
            KeyPoints = keyPoints,
            MentionedEntities = entities,
            Topics = topics,
            SourceCount = 1,
            CompressionRatio = CalculateCompressionRatio(messageContent, keyPoints)
        };

        _logger.LogDebug(
            "[MemorySummarizer] Summarized message: {Length} chars → {SummaryLength} chars (ratio: {Ratio:F2})",
            messageContent.Length, summary.Content.Length, summary.CompressionRatio);

        return summary;
    }

    /// <summary>
    /// Summarize a conversation thread into a cohesive overview.
    /// </summary>
    public MemorySummary SummarizeThread(
        List<string> messages,
        SummarizationContext? context = null)
    {
        if (messages == null || messages.Count == 0)
        {
            return MemorySummary.Empty;
        }

        context ??= new SummarizationContext();

        // For long threads, chunk and summarize progressively
        if (messages.Count > MaxChunkSize)
        {
            return SummarizeLongThread(messages, context);
        }

        // Summarize all messages together
        var allKeyPoints = new List<string>();
        var allEntities = new HashSet<string>();
        var allTopics = new HashSet<string>();

        foreach (var message in messages)
        {
            allKeyPoints.AddRange(ExtractKeyPoints(message));
            foreach (var entity in ExtractMentionedEntities(message))
            {
                allEntities.Add(entity);
            }
            foreach (var topic in ExtractTopics(message))
            {
                allTopics.Add(topic);
            }
        }

        // Deduplicate and rank key points
        var rankedKeyPoints = RankAndDeduplicateKeyPoints(allKeyPoints, context);

        var threadSummary = GenerateThreadSummary(messages, rankedKeyPoints, allEntities.ToList());

        var originalLength = messages.Sum(m => m.Length);
        
        return new MemorySummary
        {
            Level = SummaryLevel.Thread,
            Content = threadSummary,
            KeyPoints = rankedKeyPoints,
            MentionedEntities = allEntities.ToList(),
            Topics = allTopics.ToList(),
            SourceCount = messages.Count,
            CompressionRatio = CalculateCompressionRatio(originalLength, threadSummary.Length)
        };
    }

    /// <summary>
    /// Summarize multiple related threads into a topic-level overview.
    /// </summary>
    public MemorySummary SummarizeTopic(
        List<MemorySummary> threadSummaries,
        string topicName,
        SummarizationContext? context = null)
    {
        if (threadSummaries == null || threadSummaries.Count == 0)
        {
            return MemorySummary.Empty;
        }

        context ??= new SummarizationContext();

        // Aggregate all key points and entities across threads
        var allKeyPoints = new List<string>();
        var allEntities = new HashSet<string>();
        var allTopics = new HashSet<string>();

        foreach (var summary in threadSummaries)
        {
            allKeyPoints.AddRange(summary.KeyPoints);
            foreach (var entity in summary.MentionedEntities)
            {
                allEntities.Add(entity);
            }
            foreach (var topic in summary.Topics)
            {
                allTopics.Add(topic);
            }
        }

        // Extract patterns and recurring themes
        var patterns = ExtractRecurringPatterns(threadSummaries);
        var topLevelPoints = RankAndDeduplicateKeyPoints(allKeyPoints, context, topN: 10);

        var topicSummary = GenerateTopicSummary(
            topicName,
            topLevelPoints,
            patterns,
            allEntities.ToList());

        return new MemorySummary
        {
            Level = SummaryLevel.Topic,
            Content = topicSummary,
            KeyPoints = topLevelPoints,
            MentionedEntities = allEntities.ToList(),
            Topics = allTopics.ToList(),
            SourceCount = threadSummaries.Sum(s => s.SourceCount),
            CompressionRatio = CalculateAverageCompressionRatio(threadSummaries),
            RecurringPatterns = patterns
        };
    }

    /// <summary>
    /// Navigate hierarchical summaries (drill down from topic → thread → message).
    /// </summary>
    public HierarchicalSummary BuildHierarchy(
        MemorySummary topicSummary,
        List<MemorySummary> threadSummaries,
        List<MemorySummary> messageSummaries)
    {
        return new HierarchicalSummary
        {
            TopLevel = topicSummary,
            ThreadLevel = threadSummaries,
            MessageLevel = messageSummaries,
            TotalLevels = 3,
            TotalSources = messageSummaries.Count
        };
    }

    private MemorySummary SummarizeLongThread(List<string> messages, SummarizationContext context)
    {
        // Chunk messages and create intermediate summaries
        var chunks = ChunkMessages(messages, MaxChunkSize);
        var chunkSummaries = new List<MemorySummary>();

        foreach (var chunk in chunks)
        {
            chunkSummaries.Add(SummarizeThread(chunk, context));
        }

        // Combine chunk summaries into final thread summary
        return SummarizeTopic(chunkSummaries, "Long Thread", context) with
        {
            Level = SummaryLevel.Thread
        };
    }

    private List<string> ExtractKeyPoints(string content)
    {
        // Simple extraction: sentences ending with important markers
        var sentences = content.Split(new[] { '.', '!', '?' }, StringSplitOptions.RemoveEmptyEntries);
        var keyPoints = new List<string>();

        foreach (var sentence in sentences)
        {
            var trimmed = sentence.Trim();
            if (trimmed.Length < 10) continue; // Skip very short sentences

            // Heuristic: sentences with certain patterns are key points
            if (ContainsKeyIndicators(trimmed))
            {
                keyPoints.Add(trimmed);
            }
        }

        // If no key points found, take first sentence
        if (keyPoints.Count == 0 && sentences.Length > 0)
        {
            keyPoints.Add(sentences[0].Trim());
        }

        return keyPoints;
    }

    private List<string> ExtractMentionedEntities(string content)
    {
        // Simple pattern: capitalized words (proper nouns)
        var words = content.Split(new[] { ' ', ',', '.', '!', '?', ';', ':', '\n', '\r', '\t' },
                                  StringSplitOptions.RemoveEmptyEntries);
        
        var entities = new HashSet<string>();
        
        foreach (var word in words)
        {
            if (word.Length > 2 && char.IsUpper(word[0]) && word.All(c => char.IsLetter(c) || c == '\''))
            {
                entities.Add(word);
            }
        }

        return entities.ToList();
    }

    private List<string> ExtractTopics(string content)
    {
        // Simple topic extraction: look for topic indicators
        var topics = new List<string>();
        var lowerContent = content.ToLowerInvariant();

        var topicPatterns = new Dictionary<string, string[]>
        {
            { "Technical", new[] { "code", "algorithm", "system", "database", "api" } },
            { "Planning", new[] { "plan", "schedule", "deadline", "milestone", "roadmap" } },
            { "Discussion", new[] { "discuss", "talk", "meeting", "conversation", "chat" } },
            { "Problem", new[] { "issue", "bug", "error", "problem", "fix" } },
            { "Feature", new[] { "feature", "functionality", "capability", "enhancement" } }
        };

        foreach (var (topic, keywords) in topicPatterns)
        {
            if (keywords.Any(k => lowerContent.Contains(k)))
            {
                topics.Add(topic);
            }
        }

        return topics;
    }

    private bool ContainsKeyIndicators(string sentence)
    {
        var lowerSentence = sentence.ToLowerInvariant();
        
        var keyIndicators = new[]
        {
            "important", "note", "remember", "decided", "agreed",
            "should", "must", "will", "need", "plan", "goal"
        };

        return keyIndicators.Any(indicator => lowerSentence.Contains(indicator));
    }

    private List<string> RankAndDeduplicateKeyPoints(
        List<string> keyPoints,
        SummarizationContext context,
        int topN = 5)
    {
        // Score each key point by length and importance indicators
        var scored = keyPoints
            .Distinct()
            .Select(kp => new
            {
                KeyPoint = kp,
                Score = CalculateKeyPointScore(kp, context)
            })
            .OrderByDescending(x => x.Score)
            .Take(topN)
            .Select(x => x.KeyPoint)
            .ToList();

        return scored;
    }

    private double CalculateKeyPointScore(string keyPoint, SummarizationContext context)
    {
        double score = 0.0;

        // Length factor (prefer medium-length points)
        if (keyPoint.Length > 20 && keyPoint.Length < 200)
            score += 1.0;

        // Importance indicators
        var lowerPoint = keyPoint.ToLowerInvariant();
        if (ContainsKeyIndicators(lowerPoint))
            score += 2.0;

        // Entity mentions
        var entities = ExtractMentionedEntities(keyPoint);
        score += entities.Count * 0.5;

        return score;
    }

    private List<string> ExtractRecurringPatterns(List<MemorySummary> summaries)
    {
        // Find key points that appear in multiple summaries
        var keyPointFrequency = new Dictionary<string, int>();

        foreach (var summary in summaries)
        {
            foreach (var keyPoint in summary.KeyPoints)
            {
                var normalized = keyPoint.ToLowerInvariant().Trim();
                keyPointFrequency[normalized] = keyPointFrequency.GetValueOrDefault(normalized, 0) + 1;
            }
        }

        // Extract patterns that appear in at least 2 summaries
        var patterns = keyPointFrequency
            .Where(kvp => kvp.Value >= 2)
            .OrderByDescending(kvp => kvp.Value)
            .Take(5)
            .Select(kvp => $"{kvp.Key} (mentioned {kvp.Value} times)")
            .ToList();

        return patterns;
    }

    private string GenerateMessageSummary(string content, List<string> keyPoints)
    {
        if (keyPoints.Count == 0)
        {
            // Fallback: first 100 chars
            return content.Length > 100 ? content.Substring(0, 100) + "..." : content;
        }

        // Use first key point as summary
        return keyPoints[0];
    }

    private string GenerateThreadSummary(
        List<string> messages,
        List<string> keyPoints,
        List<string> entities)
    {
        var summary = $"Conversation with {messages.Count} messages";
        
        if (entities.Count > 0)
        {
            summary += $" discussing {string.Join(", ", entities.Take(3))}";
        }

        if (keyPoints.Count > 0)
        {
            summary += $". Key points: {string.Join("; ", keyPoints.Take(3))}";
        }

        return summary;
    }

    private string GenerateTopicSummary(
        string topicName,
        List<string> keyPoints,
        List<string> patterns,
        List<string> entities)
    {
        var summary = $"Topic: {topicName}.";

        if (patterns.Count > 0)
        {
            summary += $" Recurring themes: {string.Join("; ", patterns.Take(2))}.";
        }

        if (keyPoints.Count > 0)
        {
            summary += $" Main points: {string.Join("; ", keyPoints.Take(3))}.";
        }

        if (entities.Count > 0)
        {
            summary += $" Key entities: {string.Join(", ", entities.Take(5))}.";
        }

        return summary;
    }

    private double CalculateCompressionRatio(string original, List<string> keyPoints)
    {
        var summaryLength = keyPoints.Sum(kp => kp.Length);
        return CalculateCompressionRatio(original.Length, summaryLength);
    }

    private double CalculateCompressionRatio(int originalLength, int summaryLength)
    {
        if (originalLength == 0) return 0.0;
        return (double)summaryLength / originalLength;
    }

    private double CalculateAverageCompressionRatio(List<MemorySummary> summaries)
    {
        if (summaries.Count == 0) return 0.0;
        return summaries.Average(s => s.CompressionRatio);
    }

    private List<List<string>> ChunkMessages(List<string> messages, int chunkSize)
    {
        var chunks = new List<List<string>>();
        
        for (int i = 0; i < messages.Count; i += chunkSize)
        {
            chunks.Add(messages.Skip(i).Take(chunkSize).ToList());
        }

        return chunks;
    }
}

/// <summary>
/// Context for summarization process.
/// </summary>
public sealed record SummarizationContext
{
    public string? ConversationTopic { get; init; }
    public List<string>? PriorityKeywords { get; init; }
    public int MaxSummaryLength { get; init; } = 500;
}

/// <summary>
/// A memory summary at various levels.
/// </summary>
public sealed record MemorySummary
{
    public required SummaryLevel Level { get; init; }
    public required string Content { get; init; }
    public required List<string> KeyPoints { get; init; }
    public required List<string> MentionedEntities { get; init; }
    public required List<string> Topics { get; init; }
    public required int SourceCount { get; init; }
    public required double CompressionRatio { get; init; }
    public List<string>? RecurringPatterns { get; init; }

    public static MemorySummary Empty => new()
    {
        Level = SummaryLevel.Message,
        Content = string.Empty,
        KeyPoints = new List<string>(),
        MentionedEntities = new List<string>(),
        Topics = new List<string>(),
        SourceCount = 0,
        CompressionRatio = 0.0
    };
}

/// <summary>
/// Hierarchical summary with drill-down capability.
/// </summary>
public sealed record HierarchicalSummary
{
    public required MemorySummary TopLevel { get; init; }
    public required List<MemorySummary> ThreadLevel { get; init; }
    public required List<MemorySummary> MessageLevel { get; init; }
    public required int TotalLevels { get; init; }
    public required int TotalSources { get; init; }
}

public enum SummaryLevel
{
    Message,
    Thread,
    Topic
}
