using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.KnowledgeGraph;

/// <summary>
/// Phase 7.3: Extracts named entities from conversation text.
/// Uses pattern-based extraction with confidence scoring.
/// </summary>
public sealed class EntityExtractor
{
    private readonly ILogger<EntityExtractor> _logger;

    // Common person name patterns (simplified for demonstration)
    private static readonly string[] CommonTitles = { "Mr", "Mrs", "Ms", "Dr", "Prof", "Sir", "Lord", "Lady" };
    private static readonly string[] Pronouns = { "he", "she", "they", "him", "her", "them", "his", "hers", "their" };

    // Location indicators
    private static readonly string[] LocationPrepositions = { "in", "at", "to", "from", "near" };

    public EntityExtractor(ILogger<EntityExtractor> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Extract entities from text with optional context for improved accuracy.
    /// </summary>
    public List<ExtractedEntity> ExtractEntities(
        string text,
        ExtractionContext? context = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new List<ExtractedEntity>();

        var entities = new List<ExtractedEntity>();

        // Extract different entity types
        entities.AddRange(ExtractPersons(text, context));
        entities.AddRange(ExtractLocations(text, context));
        entities.AddRange(ExtractOrganizations(text, context));
        entities.AddRange(ExtractDateTimes(text, context));
        entities.AddRange(ExtractTopics(text, context, entities)); // Pass already-extracted entities

        // Deduplicate and normalize
        entities = DeduplicateEntities(entities);

        _logger.LogDebug(
            "[EntityExtractor] Extracted {Count} entities from text (length: {Length})",
            entities.Count, text.Length);

        return entities;
    }

    private List<ExtractedEntity> ExtractPersons(string text, ExtractionContext? context)
    {
        var entities = new List<ExtractedEntity>();

        // Pattern 1: Title + Capitalized name (with optional period)
        var titlePattern = $@"\b({string.Join("|", CommonTitles)})\.?\s+([A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)\b";
        foreach (Match match in Regex.Matches(text, titlePattern))
        {
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Person,
                Value = match.Groups[2].Value.Trim(),
                Label = match.Value.Trim(),
                Confidence = 0.9,
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        // Pattern 2: Capitalized full names (FirstName LastName)
        var namePattern = @"\b([A-Z][a-z]+)\s+([A-Z][a-z]+)\b";
        foreach (Match match in Regex.Matches(text, namePattern))
        {
            // Skip if already captured by title pattern
            if (entities.Any(e => e.StartIndex == match.Index))
                continue;

            // Check if followed by location preposition (likely location, not person)
            var nextWord = GetNextWord(text, match.Index + match.Length);
            if (LocationPrepositions.Contains(nextWord?.ToLowerInvariant()))
                continue;

            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Person,
                Value = match.Value.Trim(),
                Label = match.Value.Trim(),
                Confidence = 0.7, // Lower confidence for ambiguous pattern
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        // Pattern 3: Single capitalized names in person contexts (e.g., "Alice and Bob", "John works")
        var singleNamePattern = @"\b([A-Z][a-z]+)\b";
        foreach (Match match in Regex.Matches(text, singleNamePattern))
        {
            // Skip if already captured
            if (entities.Any(e => e.StartIndex <= match.Index && e.EndIndex >= match.Index + match.Length))
                continue;

            // Check for person context indicators (and, with, told, asked, met, works, says)
            var surroundingText = ExtractSurroundingContext(text, match.Index, match.Length).ToLowerInvariant();
            bool hasPersonContext = 
                surroundingText.Contains(" and ") ||
                surroundingText.Contains(" with ") ||
                surroundingText.Contains(" told ") ||
                surroundingText.Contains(" asked ") ||
                surroundingText.Contains(" met ") ||
                surroundingText.Contains(" discussed ") ||
                surroundingText.Contains(" works ") ||
                surroundingText.Contains(" says ") ||
                surroundingText.Contains(" said ");

            if (hasPersonContext)
            {
                entities.Add(new ExtractedEntity
                {
                    Type = EntityType.Person,
                    Value = match.Value.Trim(),
                    Label = match.Value.Trim(),
                    Confidence = 0.6, // Lower confidence for single names
                    StartIndex = match.Index,
                    EndIndex = match.Index + match.Length,
                    Context = ExtractSurroundingContext(text, match.Index, match.Length)
                });
            }
        }

        return entities;
    }

    private List<ExtractedEntity> ExtractLocations(string text, ExtractionContext? context)
    {
        var entities = new List<ExtractedEntity>();

        // Pattern 1: Preposition + Capitalized place name (e.g., "in Seattle")
        var locationPattern = $@"\b({string.Join("|", LocationPrepositions)})\s+([A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)\b";
        foreach (Match match in Regex.Matches(text, locationPattern, RegexOptions.IgnoreCase))
        {
            var locationName = match.Groups[2].Value.Trim();
            
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Location,
                Value = locationName,
                Label = locationName,
                Confidence = 0.75,
                StartIndex = match.Groups[2].Index,
                EndIndex = match.Groups[2].Index + match.Groups[2].Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        // Pattern 2: Standalone capitalized places after "works/lives/based" (e.g., "works in Seattle")
        // This catches locations that Pattern 1 might miss due to case-sensitivity
        var contextLocationPattern = @"\b(works|lives|based|located|headquartered)\s+(in|at)\s+([A-Z][a-z]+(?:\s+[A-Z][a-z]+)?)\b";
        foreach (Match match in Regex.Matches(text, contextLocationPattern))
        {
            var locationName = match.Groups[3].Value.Trim();
            var locationStart = match.Groups[3].Index;
            
            // Skip if already captured
            if (entities.Any(e => e.StartIndex == locationStart))
                continue;
            
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Location,
                Value = locationName,
                Label = locationName,
                Confidence = 0.8, // Higher confidence with context
                StartIndex = locationStart,
                EndIndex = locationStart + locationName.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        return entities;
    }

    private List<ExtractedEntity> ExtractOrganizations(string text, ExtractionContext? context)
    {
        var entities = new List<ExtractedEntity>();

        // Pattern: Common organization suffixes
        var orgSuffixes = new[] { "Inc", "LLC", "Corp", "Corporation", "Ltd", "Company", "Co" };
        var orgPattern = $@"\b([A-Z][A-Za-z]+(?:\s+[A-Z][A-Za-z]+)*)\s+({string.Join("|", orgSuffixes)})\.?\b";
        
        foreach (Match match in Regex.Matches(text, orgPattern))
        {
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Organization,
                Value = match.Value.Trim().TrimEnd('.'),
                Label = match.Value.Trim().TrimEnd('.'),
                Confidence = 0.85,
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        return entities;
    }

    private List<ExtractedEntity> ExtractDateTimes(string text, ExtractionContext? context)
    {
        var entities = new List<ExtractedEntity>();

        // Pattern 1: Relative dates
        var relativeDates = new[] { "today", "tomorrow", "yesterday", "tonight", "this week", "next week", "last week",
                                     "this month", "next month", "last month", "this year", "next year", "last year" };
        foreach (var relDate in relativeDates)
        {
            var pattern = $@"\b{relDate}\b";
            foreach (Match match in Regex.Matches(text, pattern, RegexOptions.IgnoreCase))
            {
                entities.Add(new ExtractedEntity
                {
                    Type = EntityType.DateTime,
                    Value = match.Value.ToLowerInvariant(),
                    Label = match.Value,
                    Confidence = 0.95,
                    StartIndex = match.Index,
                    EndIndex = match.Index + match.Length,
                    Context = ExtractSurroundingContext(text, match.Index, match.Length)
                });
            }
        }

        // Pattern 2: Month names
        var months = new[] { "January", "February", "March", "April", "May", "June",
                             "July", "August", "September", "October", "November", "December" };
        var monthPattern = $@"\b({string.Join("|", months)})\s+(\d{{1,2}})(?:st|nd|rd|th)?,?\s+(\d{{4}})\b";
        foreach (Match match in Regex.Matches(text, monthPattern, RegexOptions.IgnoreCase))
        {
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.DateTime,
                Value = match.Value.Trim(),
                Label = match.Value.Trim(),
                Confidence = 0.9,
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        // Pattern 3: Simple dates (MM/DD/YYYY or DD/MM/YYYY)
        var datePattern = @"\b(\d{1,2})[/-](\d{1,2})[/-](\d{2,4})\b";
        foreach (Match match in Regex.Matches(text, datePattern))
        {
            entities.Add(new ExtractedEntity
            {
                Type = EntityType.DateTime,
                Value = match.Value,
                Label = match.Value,
                Confidence = 0.8,
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        return entities;
    }

    private List<ExtractedEntity> ExtractTopics(string text, ExtractionContext? context, List<ExtractedEntity> alreadyExtracted)
    {
        var entities = new List<ExtractedEntity>();

        // Topic extraction: capitalized sequences that aren't already captured
        // This is a simplified heuristic
        var topicPattern = @"\b([A-Z][a-z]+(?:\s+[A-Z][a-z]+){1,3})\b";
        foreach (Match match in Regex.Matches(text, topicPattern))
        {
            // Skip if it's a sentence start (first word after period)
            var precedingText = text.Substring(0, match.Index).TrimEnd();
            if (precedingText.Length == 0 || precedingText.EndsWith('.') || precedingText.EndsWith('!') || precedingText.EndsWith('?'))
                continue;

            // Skip if this overlaps with an already extracted entity
            var overlaps = alreadyExtracted.Any(e =>
                (match.Index >= e.StartIndex && match.Index < e.EndIndex) ||
                (match.Index + match.Length > e.StartIndex && match.Index + match.Length <= e.EndIndex) ||
                (match.Index <= e.StartIndex && match.Index + match.Length >= e.EndIndex));

            if (overlaps)
                continue;

            entities.Add(new ExtractedEntity
            {
                Type = EntityType.Topic,
                Value = match.Value.Trim(),
                Label = match.Value.Trim(),
                Confidence = 0.5, // Lower confidence for topics
                StartIndex = match.Index,
                EndIndex = match.Index + match.Length,
                Context = ExtractSurroundingContext(text, match.Index, match.Length)
            });
        }

        return entities;
    }

    private List<ExtractedEntity> DeduplicateEntities(List<ExtractedEntity> entities)
    {
        // Remove exact duplicates by value and type
        var deduplicated = new List<ExtractedEntity>();
        var seen = new HashSet<string>();

        foreach (var entity in entities.OrderByDescending(e => e.Confidence))
        {
            var key = $"{entity.Type}:{entity.Value.ToLowerInvariant()}";
            if (!seen.Contains(key))
            {
                deduplicated.Add(entity);
                seen.Add(key);
            }
        }

        return deduplicated;
    }

    private string ExtractSurroundingContext(string text, int startIndex, int length, int contextWindow = 30)
    {
        var start = Math.Max(0, startIndex - contextWindow);
        var end = Math.Min(text.Length, startIndex + length + contextWindow);
        return text.Substring(start, end - start).Trim();
    }

    private string? GetNextWord(string text, int startIndex)
    {
        var remaining = text.Substring(Math.Min(startIndex, text.Length)).TrimStart();
        var match = Regex.Match(remaining, @"^\w+");
        return match.Success ? match.Value : null;
    }
}

/// <summary>
/// Optional context to improve entity extraction accuracy.
/// </summary>
public sealed record ExtractionContext(
    string? ConversationTopic = null,
    List<string>? RecentEntities = null,
    string? Domain = null);

/// <summary>
/// An entity extracted from text.
/// </summary>
public sealed class ExtractedEntity
{
    public EntityType Type { get; init; }
    public string Value { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public double Confidence { get; init; }
    public int StartIndex { get; init; }
    public int EndIndex { get; init; }
    public string Context { get; init; } = string.Empty;
    public Dictionary<string, object>? Properties { get; init; }
}

/// <summary>
/// Types of entities that can be extracted.
/// </summary>
public enum EntityType
{
    Person,
    Location,
    Organization,
    DateTime,
    Topic,
    Custom
}
