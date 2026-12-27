using System.Text.RegularExpressions;
using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Extracts key facts and preferences from user input.
/// Primary: fast regex-based extraction (deterministic, offline).
/// Fallback: AI-assisted extraction for complex/unmatched patterns.
/// </summary>
public sealed class FactExtractor
{
    private readonly IGenerate? _aiGateway;
    private readonly ILogger<FactExtractor> _logger;

    private static readonly Regex DirectStatement = new(
        @"^(?<prefix>jarvis[, ]+)?(?:i\b|my\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Preference patterns: "I like X", "I love X", "I prefer X", "my favorite X is Y"
    private static readonly (Regex pattern, string format)[] PreferencePatterns =
    [
        (new Regex(@"\bi (?:like|love|enjoy|prefer)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User likes {0}"),
        (new Regex(@"\bmy favou?rite (\w+)\s+is\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User's favorite {0} is {1}"),
        (new Regex(@"\bi (?:(?:don['’]t|do not) (?:like|enjoy)|dislike|hate)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User dislikes {0}"),
        (new Regex(@"\b(?:i am|i['’]m) (?:really )?(?:into|interested in)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User is interested in {0}"),
    ];

    // Fact patterns: "I work at X", "my birthday is X", "I live in X", "I am X"
    private static readonly (Regex pattern, string format)[] FactPatterns =
    [
        (new Regex(@"\bi work (?:at|for)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User works at {0}"),
        (new Regex(@"\bmy (?:birthday|birth date) is\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User's birthday is {0}"),
        (new Regex(@"\bi live in\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User lives in {0}"),
        (new Regex(@"\bmy name is\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User's name is {0}"),
        (new Regex(@"\bi (?:study|major in)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User studies {0}"),
        (new Regex(@"\bi (?:speak|am fluent in)\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User speaks {0}"),
        (new Regex(@"\bmy (?:job|role|position) is\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User's job is {0}"),
        (new Regex(@"\bi (?:have|has)\s+(\w+)\s+named\s+(.+?)(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            "User has a {0} named {1}"),
    ];

    // Facts that hold ONE value at a time: a newer statement replaces the older one (F33).
    // List-like facts ("User likes X", "User speaks X") are deliberately absent.
    private static readonly Regex[] SingleValuedFactKeys =
    [
        new(@"^User's favorite \w+ is ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^User works at ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^User's birthday is ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^User lives in ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^User's name is ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^User's job is ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    /// <summary>
    /// The key a newly extracted fact supersedes, e.g. "User's favorite color is " for
    /// "User's favorite color is red"; null for facts that can hold several values.
    /// </summary>
    public static string? SupersedeKey(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        foreach (var key in SingleValuedFactKeys)
        {
            var match = key.Match(content);
            if (match.Success) return match.Value;
        }
        return null;
    }

    public FactExtractor(ILogger<FactExtractor> logger, IGenerate? aiGateway = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _aiGateway = aiGateway;
    }

    /// <summary>
    /// Extract facts and preferences from user input.
    /// Returns a list of (recordType, content) pairs.
    /// </summary>
    public async Task<List<(MemoryRecordType Type, string Content)>> ExtractAsync(string userInput, CancellationToken ct = default)
    {
        var results = new List<(MemoryRecordType, string)>();
        if (string.IsNullOrWhiteSpace(userInput)) return results;

        // Phase 1: Fast deterministic regex extraction
        var regexResults = Extract(userInput);
        results.AddRange(regexResults);

        // Phase 2: AI-assisted extraction for complex/unmatched patterns
        // Only run if we have AI gateway and regex found few/no results
        // ...and only when the message can state something about the user. Device commands,
        // questions and greetings ("set volume to 50", "what's the weather") never contain
        // facts to keep, yet used to cost an AI call after every single turn.
        if (_aiGateway != null && results.Count < 2 && MayStatePersonalInfo(userInput))
        {
            try
            {
                var aiResults = await ExtractWithAIAsync(userInput, ct);
                results.AddRange(aiResults);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[FactExtractor] AI extraction failed, using regex-only results");
            }
        }

        // Deduplicate
        return results.Distinct().ToList();
    }

    private static readonly Regex FirstPerson = new(
        @"\b(i|i'm|im|i've|i'd|i'll|my|mine|me|myself|we|we're|our|ours|us)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Self-descriptions worth remembering even inside a command ("take a note my code is 42").
    private static readonly Regex SelfStatement = new(
        @"\b(i am|i'm|im|i was|i've|i have|i had|i like|i love|i enjoy|i prefer|i hate|i dislike|i don't like|i do not like|" +
        @"i work|i live|i study|i want|i need|i plan|i'm planning|i usually|i always|i never|" +
        @"my name|my \w+(?: \w+)? (?:is|are|was|were)|we are|we're|our \w+(?: \w+)? (?:is|are))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Leading words of device commands and questions.
    private static readonly Regex CommandOrQuestionStart = new(
        @"^(?:(?:hey |ok |okay )?jarvis[, ]+|please |can you |could you |would you )*" +
        @"(open|close|launch|start|run|stop|set|turn|increase|decrease|raise|lower|mute|unmute|play|pause|resume|skip|next|previous|" +
        @"create|make|delete|remove|move|copy|rename|find|search|show|list|hide|minimize|maximize|focus|switch|take|capture|" +
        @"remind|snooze|cancel|schedule|read|summarize|translate|check|lock|sleep|restart|shut|shutdown|log|sign|export|import|" +
        @"enable|disable|toggle|arrange|tile|ping|go|navigate|browse|download|upload|send|email|compose|call|" +
        @"type|press|hit|click|double|right|scroll|paste|undo|redo|select|refresh|reload|end|kill|terminate|quit|" +
        @"what|what's|whats|how|why|when|where|who|which|is|are|am|was|were|have|has|should|can|could|would|will|do|does|did|tell|give|get)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Cheap local check: could this message state a fact or preference about the user?
    /// Needs a first-person reference; a command or question qualifies only when it also
    /// contains a self-description. Errs towards true for plain statements.
    /// </summary>
    public static bool MayStatePersonalInfo(string userInput)
    {
        if (string.IsNullOrWhiteSpace(userInput)) return false;
        var text = userInput.Trim();
        if (!FirstPerson.IsMatch(text)) return false;
        // Reminders, alarms and timers are saved locally by the scheduler: their text is not sent to the AI
        // ("remind me I have a meeting at 5").
        if (ReminderCommand.IsMatch(text)) return false;
        if (!CommandOrQuestionStart.IsMatch(text)) return true;
        // "what do I have tomorrow", "can I …": a question about the user, not a statement by them.
        return SelfStatement.IsMatch(InvertedQuestion.Replace(text, " "));
    }

    private static readonly Regex ReminderCommand = new(
        @"\b(?:remind(?:er|ers|ing)?|alarms?|timers?|snooze|nag\s+me|pester\s+me|wake\s+me)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InvertedQuestion = new(
        @"\b(?:do|did|does|can|could|should|will|would|shall|have|am|was)\s+i\s+\w+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Synchronous regex-only extraction for backward compatibility and fast path.
    /// </summary>
    public static List<(MemoryRecordType Type, string Content)> Extract(string userInput)
    {
        var results = new List<(MemoryRecordType, string)>();
        if (string.IsNullOrWhiteSpace(userInput)) return results;
        var statement = userInput.Trim();
        var direct = DirectStatement.Match(statement);
        if (!direct.Success || statement.EndsWith('?')) return results;
        statement = statement[direct.Groups["prefix"].Length..];

        foreach (var (pattern, format) in PreferencePatterns)
        {
            var matches = pattern.Matches(statement).Where(match => match.Index == 0);
            foreach (Match m in matches)
            {
                var groups = m.Groups.Cast<Group>().Skip(1).Select(g => g.Value.Trim()).ToArray();
                var content = string.Format(format, groups);
                if (!string.IsNullOrWhiteSpace(content) && content.Length < 200)
                    results.Add((MemoryRecordType.ExplicitPreference, content));
            }
        }

        foreach (var (pattern, format) in FactPatterns)
        {
            var matches = pattern.Matches(statement).Where(match => match.Index == 0);
            foreach (Match m in matches)
            {
                var groups = m.Groups.Cast<Group>().Skip(1).Select(g => g.Value.Trim()).ToArray();
                var content = string.Format(format, groups);
                if (!string.IsNullOrWhiteSpace(content) && content.Length < 200)
                    results.Add((MemoryRecordType.SemanticPersonalMemory, content));
            }
        }

        return results.Distinct().ToList();
    }

    private async Task<List<(MemoryRecordType, string)>> ExtractWithAIAsync(string userInput, CancellationToken ct)
    {
        var results = new List<(MemoryRecordType, string)>();

        if (_aiGateway == null) return results;

        try
        {
            // Build focused prompt for fact extraction
            var prompt = BuildExtractionPrompt(userInput);

            // Create ContextPackage with the prompt as a context item
            var contextPackage = new ContextPackage
            {
                Items = new[]
                {
                    new ContextItem
                    {
                        Source = ContextItemSource.CurrentTurn,
                        Sensitivity = PrivacyTier.Sensitive,
                        Content = prompt,
                        ProvenanceNote = "fact-extraction",
                        AsOf = DateTimeOffset.UtcNow
                    }
                },
                ExclusionSummary = "Fact extraction prompt",
                Degraded = false,
                TotalTokensUsed = EstimateTokens(prompt),
                CorrelationId = CorrelationId.New()
            };

            var request = new GenerationRequest
            {
                Context = contextPackage,
                Modality = GenerationModality.FreeText,
                CorrelationId = contextPackage.CorrelationId,
                PrivacyClassification = PrivacyTier.Sensitive,
                Deadline = TimeSpan.FromSeconds(5),
                MaxTokens = 500,
                Temperature = 0.1,
                StreamingEnabled = false,
                IsInternalTask = true
            };

            var fullText = string.Empty;
            await foreach (var fragment in _aiGateway.GenerateStreamAsync(request, ct))
            {
                if (fragment.Kind == GenerationFragmentKind.TextChunk)
                    fullText += fragment.TextChunk ?? string.Empty;
                else if (fragment.Kind == GenerationFragmentKind.FinalResult && fragment.FinalResult is { } final)
                {
                    if (final.Error is not null) return results;
                    fullText = final.FullText;
                }
            }

            if (!string.IsNullOrWhiteSpace(fullText))
            {
                var aiFacts = ParseAIExtraction(fullText);
                results.AddRange(aiFacts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[FactExtractor] AI extraction error");
        }

        return results;
    }

    private static string BuildExtractionPrompt(string userInput)
    {
        return $$"""
            Extract key facts and preferences from this user message. Return ONLY a JSON array of objects with these fields:
            - "type": "preference" or "fact"
            - "content": human-readable fact statement (max 200 chars)
            - "confidence": 0.0 to 1.0

            Categories to extract:
            - Preferences: likes, dislikes, favorites, interests
            - Personal: name, birthday, location, identity
            - Work/Education: job, company, role, study field
            - Relationships: people, pets with names
            - Goals/Plans: projects, routines, intentions

            IGNORE: transient statements, questions, commands, greetings, filler.

            User: "{{userInput}}"

            JSON:
            """;
    }

    private static List<(MemoryRecordType, string)> ParseAIExtraction(string jsonText)
    {
        var results = new List<(MemoryRecordType, string)>();

        try
        {
            // Try to parse as JSON array
            var extracted = JsonSerializer.Deserialize<JsonElement>(jsonText.Trim());
            
            if (extracted.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in extracted.EnumerateArray())
                {
                    if (item.TryGetProperty("type", out var typeProp) &&
                        item.TryGetProperty("content", out var contentProp) &&
                        item.TryGetProperty("confidence", out var confProp))
                    {
                        var type = typeProp.GetString()?.ToLowerInvariant();
                        var content = contentProp.GetString()?.Trim();
                        var confidence = confProp.GetDouble();

                        if (!string.IsNullOrWhiteSpace(content) && 
                            content.Length < 200 && 
                            confidence >= 0.6)
                        {
                            var recordType = type switch
                            {
                                "preference" => MemoryRecordType.ExplicitPreference,
                                "fact" => MemoryRecordType.SemanticPersonalMemory,
                                _ => MemoryRecordType.SemanticPersonalMemory
                            };
                            results.Add((recordType, content));
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // JSON parsing failed - ignore AI results
        }

        return results;
    }

    private static int EstimateTokens(string text)
    {
        // Rough estimate: ~4 characters per token
        return Math.Max(1, text.Length / 4);
    }
}