using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Understanding;

/// <summary>
/// Resolves pronouns in user input by querying EntityContextStack.
/// 
/// Supported pronouns: "it", "that", "this" (singular), "them", "those" (plural).
/// 
/// Resolution strategy:
/// 1. Detect pronoun in input
/// 2. Infer entity type from command verb (e.g., "close" → Window)
/// 3. Query EntityContextStack for most recent entity of that type
/// 4. Replace pronoun with entity identifier (e.g., "it" → "notepad")
/// 
/// Edge cases:
/// - No entity in context → return original input unchanged
/// - Ambiguous type (no verb match) → query all types, take most recent
/// - Plural pronoun → expand to multiple entities if available
/// </summary>
public sealed class PronounResolver
{
    private static readonly string[] _singularPronouns = ["it", "that", "this"];
    private static readonly string[] _pluralPronouns = ["them", "those"];

    private static readonly Regex DemonstrativeEntityPhrase = new(
        @"\b(?:that|those)\s+(?<noun>file|files|folder|folders|directory|directories|reminder|reminders|window|windows|app|apps|application|applications|program|programs|document|documents)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CreatedEntityPhrase = new(
        @"\bthe\s+(?<noun>file|folder|directory|reminder|window|app|application|program|document)\s+(?:that\s+)?i\s+(?:just\s+)?(?:created|made|renamed|opened|launched|saved|set|added)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    
    private readonly ILogger<PronounResolver> _logger;
    
    public PronounResolver(ILogger<PronounResolver> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// True when the command points back at something named earlier ("minimize it",
    /// "close them"), using the same rules resolution uses.
    /// </summary>
    public static bool HasBackReference(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || InputCommandParser.NamedShortcut(input) is not null)
            return false;
        var lower = input.ToLowerInvariant();
        return _singularPronouns.Any(p => ContainsStandaloneWord(lower, p) && IsReferringUse(lower, p) &&
                                          !IsCopulaConstruction(lower, p)) ||
               _pluralPronouns.Any(p => ContainsStandaloneWord(lower, p) && IsReferringUse(lower, p));
    }

    /// <summary>True when this pronoun is used as a reference in the clause, by the rules resolution uses.</summary>
    internal static bool RefersBack(string clause, string pronoun)
    {
        var lower = clause.ToLowerInvariant();
        pronoun = pronoun.ToLowerInvariant();
        return IsReferringUse(lower, pronoun) && !IsCopulaConstruction(lower, pronoun);
    }

    internal static bool CanMatchWithEarlierTarget(string input, IEnumerable<string> identifiers)
    {
        var lower = input.ToLowerInvariant();
        return _singularPronouns.Any(pronoun =>
            ContainsStandaloneWord(lower, pronoun) && IsReferringUse(lower, pronoun) &&
            !IsCopulaConstruction(lower, pronoun) && identifiers.Any(identifier =>
                DeterministicCommandMatcher.TryMatch(ReplaceStandaloneWord(input, pronoun, identifier)) is not null));
    }
    
    /// <summary>
    /// Attempt to resolve pronouns in input text.
    /// Returns original text if no pronouns detected or no matching entity found.
    /// </summary>
    public string TryResolve(string input, Guid sessionId, IEntityContextTracker tracker)
    {
        if (string.IsNullOrWhiteSpace(input))
            return input;

        // "save it", "copy that", "undo this" are key presses on the window in front, not a back-reference:
        // "save it" became "save C:\...\Documents\R16Test3" (a folder from an earlier turn) and then CreateFile.
        if (InputCommandParser.NamedShortcut(input) is not null)
            return input;

        // "isko minimize karo", "उसे सामने लाओ"
        if (SegmentReference.FindHindi(input) is { Plural: false } hindi)
        {
            EntityType? wanted = hindi.Entity switch
            {
                ReferredEntity.File => EntityType.File,
                ReferredEntity.Folder => EntityType.Folder,
                ReferredEntity.Application => EntityType.Window,
                _ => InferEntityTypeFromReference(hindi.Text) ?? InferEntityTypeFromCommand(input)
            };
            return tracker.Query(sessionId, wanted, limit: 1) is [var latest]
                ? hindi.Text.Replace(SegmentReference.Placeholder, CommandName(latest), StringComparison.Ordinal)
                : input;
        }

        // A demonstrative or created-object phrase names the expected entity type
        // ("that file", "the reminder I just created") and resolves against it.
        var phraseResolved = TryResolveEntityNounPhrase(input, sessionId, tracker);
        if (phraseResolved is not null)
            return phraseResolved;

        var lower = input.ToLowerInvariant();
        
        // Check for singular pronouns
        foreach (var pronoun in _singularPronouns)
        {
            if (ContainsStandaloneWord(lower, pronoun))
            {
                if (!IsReferringUse(lower, pronoun))
                {
                    _logger.LogDebug("[PronounResolver] '{Pronoun}' is not a back-reference in '{Input}'; skipping.",
                        pronoun, input);
                    continue;
                }

                // Copula guard: skip resolution when the pronoun is the sentence subject
                // immediately followed by a copula verb (e.g., "it is already open").
                // These are descriptive statements, not commands referencing a prior entity.
                if (IsCopulaConstruction(lower, pronoun))
                {
                    _logger.LogDebug("[PronounResolver] Copula construction detected for '{Pronoun}' in '{Input}'; skipping resolution.",
                        pronoun, input);
                    return input;
                }

                var resolvedText = ResolveSingularPronoun(input, pronoun, sessionId, tracker);
                if (resolvedText != input)
                    return resolvedText;
            }
        }
        
        // Check for plural pronouns
        foreach (var pronoun in _pluralPronouns)
        {
            if (ContainsStandaloneWord(lower, pronoun) && IsReferringUse(lower, pronoun))
            {
                var resolvedText = ResolvePluralPronoun(input, pronoun, sessionId, tracker);
                if (resolvedText != input)
                    return resolvedText;
            }
        }
        
        return input; // No pronouns found or resolution failed
    }
    
    private string ResolveSingularPronoun(
        string input, 
        string pronoun, 
        Guid sessionId, 
        IEntityContextTracker tracker)
    {
        // Infer entity type from command context
        var entityType = InferEntityTypeFromCommand(input);

        // Without a typed command, a bare pronoun is only safe when the recent
        // entities all identify one object; otherwise ask instead of guessing.
        if (entityType is null)
        {
            var candidates = tracker.Query(sessionId, null, limit: 5);
            if (candidates.Count == 0)
            {
                _logger.LogDebug("[PronounResolver] No entity found for pronoun '{Pronoun}' in session {SessionId}",
                    pronoun, sessionId);
                return input;
            }
            var distinct = candidates.Select(CommandName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
            if (distinct.Count > 1)
            {
                _logger.LogDebug("[PronounResolver] Ambiguous '{Pronoun}' reference in session {SessionId}; not resolving",
                    pronoun, sessionId);
                return input;
            }
        }
        
        // Query recent entities of the inferred type; more than one distinct object is ambiguous.
        var entities = tracker.Query(sessionId, entityType, limit: 5);
        
        if (entities.Count == 0)
        {
            _logger.LogDebug("[PronounResolver] No entity found for pronoun '{Pronoun}' in session {SessionId}",
                pronoun, sessionId);
            return input; // No entity to resolve
        }

        if (entities.Select(CommandName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
        {
            _logger.LogDebug("[PronounResolver] Ambiguous '{Pronoun}' reference in session {SessionId}; not resolving",
                pronoun, sessionId);
            return input;
        }
        
        var entity = entities[0];
        
        // Replace pronoun with entity identifier
        // Use word-boundary-safe replacement to avoid replacing "item" when searching for "it"
        var resolved = ReplaceStandaloneWord(input, pronoun,
            entityType == EntityType.Window ? CommandName(entity) : entity.Identifier);
        
        _logger.LogInformation("[PronounResolver] Resolved '{Pronoun}' → '{Identifier}' (type={Type})",
            pronoun, entity.Identifier, entity.Type);
        
        return resolved;
    }
    
    private string ResolvePluralPronoun(
        string input, 
        string pronoun, 
        Guid sessionId, 
        IEntityContextTracker tracker)
    {
        // Infer entity type from command
        var entityType = InferEntityTypeFromCommand(input);
        
        // Query for multiple recent entities
        var entities = tracker.Query(sessionId, entityType, limit: 5);
        
        if (entities.Count == 0)
            return input;
        
        // Expand plural pronoun to compound command
        // "close them" → "close notepad and close chrome"
        var resolved = ExpandPluralPronoun(input, pronoun, entities);
        
        _logger.LogInformation("[PronounResolver] Resolved plural '{Pronoun}' → {Count} entities",
            pronoun, entities.Count);
        
        return resolved;
    }
    
    private string? TryResolveEntityNounPhrase(string input, Guid sessionId, IEntityContextTracker tracker)
    {
        var match = CreatedEntityPhrase.Match(input);
        if (!match.Success) match = DemonstrativeEntityPhrase.Match(input);
        if (!match.Success) return null;

        var noun = match.Groups["noun"].Value;
        if (noun.EndsWith("s", StringComparison.OrdinalIgnoreCase)) return null;
        var type = noun.ToLowerInvariant() switch
        {
            "file" or "document" => EntityType.File,
            "folder" or "directory" => EntityType.Folder,
            "reminder" => EntityType.Reminder,
            "window" or "app" or "application" or "program" => EntityType.Window,
            _ => (EntityType?)null
        };
        if (type is null) return null;

        var entities = tracker.Query(sessionId, type, limit: 5);
        var identities = entities.Select(CommandName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (identities.Count != 1) return input;
        var entity = entities[0];
        var replacement = type == EntityType.Window ? CommandName(entity) : entity.Identifier;
        return input.Remove(match.Index, match.Length).Insert(match.Index, replacement);
    }

    /// <summary>An app launched by its full path is named by its executable in a window command.</summary>
    private static string CommandName(EntityReference entity) =>
        entity.Type is EntityType.Window or EntityType.Application && Path.IsPathRooted(entity.Identifier)
            ? Path.GetFileName(entity.Identifier) : entity.Identifier;

    /// <summary>
    /// Infer entity type from command verb.
    /// Uses word-boundary-aware matching (MEDIUM-1 resolution).
    /// </summary>
    private EntityType? InferEntityTypeFromCommand(string input)
    {
        var lower = input.ToLowerInvariant();
        
        // Window operations (word-boundary safe)
        if (ContainsVerb(lower, "close") || ContainsVerb(lower, "minimize") || 
            ContainsVerb(lower, "maximize") || ContainsVerb(lower, "focus") ||
            ContainsVerb(lower, "bring") || ContainsVerb(lower, "restore"))
            return EntityType.Window;
        
        // File operations
        if (ContainsVerb(lower, "delete"))
        {
            if (lower.Contains("folder")) return EntityType.Folder;
            if (lower.Contains("file")) return EntityType.File;
            // Default to File for "delete it" (most common)
            return EntityType.File;
        }
        
        // Reminder operations
        if (ContainsVerb(lower, "snooze") || ContainsVerb(lower, "cancel") || 
            ContainsVerb(lower, "reschedule") || ContainsVerb(lower, "postpone") ||
            ContainsVerb(lower, "modify") || ContainsVerb(lower, "change") ||
            ContainsVerb(lower, "update"))
        {
            // These verbs strongly indicate a reminder when used with pronouns
            // Return Reminder type so the context stack is queried for reminders first
            return EntityType.Reminder;
        }
        
        // Process operations
        if (ContainsVerb(lower, "kill") || ContainsVerb(lower, "terminate"))
            return EntityType.Process;
        
        return null; // No type filter (query all types)
    }
    
    /// <summary>
    /// The command's own matched argument tells which kind of thing the reference fills
    /// ("EarlierStepTarget बंद करो" → windowPattern), whatever language the verb is in.
    /// </summary>
    private static EntityType? InferEntityTypeFromReference(string referenceText)
    {
        if (DeterministicCommandMatcher.TryMatch(referenceText) is not { } match)
            return null;
        var argument = match.Entities.FirstOrDefault(kv => SegmentReference.IsPlaceholder(kv.Value)).Key;
        return string.Equals(argument, "windowPattern", StringComparison.OrdinalIgnoreCase)
            ? EntityType.Window
            : null;
    }

    /// <summary>
    /// MEDIUM-1 RESOLUTION: Word-boundary-aware verb matching.
    /// "close" matches "close it" but NOT "disclose it" or "enclose it".
    /// </summary>
    private static bool ContainsVerb(string text, string verb)
    {
        int idx = 0;
        while ((idx = text.IndexOf(verb, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetter(text[idx - 1]);
            bool rightOk = idx + verb.Length >= text.Length || !char.IsLetter(text[idx + verb.Length]);
            if (leftOk && rightOk) return true;
            idx += verb.Length;
        }
        return false;
    }
    
    // Words that may follow a pronoun used as an object ("close that please", "move it to …").
    private static readonly HashSet<string> _pronounFollowers = new(StringComparer.OrdinalIgnoreCase)
    {
        "please", "now", "again", "too", "also", "up", "down", "back", "out", "off", "on", "in",
        "into", "to", "for", "from", "at", "with", "by", "and", "then", "as", "here", "there"
    };

    private static readonly HashSet<string> _currentThingNouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "window", "tab", "page", "site", "website", "app", "application", "program"
    };

    // Tracked entity kinds: "this folder", "that window", "those files" refer back to them.
    private static readonly HashSet<string> _entityNouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "file", "files", "folder", "folders", "directory", "window", "windows", "app", "apps",
        "application", "applications", "program", "process", "processes", "reminder", "reminders",
        "tab", "tabs", "page", "site", "website", "document", "one", "ones"
    };

    /// <summary>
    /// True when the pronoun refers back to an earlier entity of the conversation.
    /// False when:
    /// - "that"/"this"/"those" is a determiner or conjunction ("remember that my …",
    ///   "summarize this text", "close those windows") rather than a pronoun;
    /// - the utterance has an earlier clause ("create a folder X and then … inside it"),
    ///   so the antecedent is in the same command and is resolved by compound/plan handling,
    ///   not by substituting a stale entity from session history.
    /// </summary>
    private static bool IsReferringUse(string lower, string pronoun)
    {
        var match = Regex.Match(lower, $@"\b{Regex.Escape(pronoun)}\b");
        if (!match.Success) return false;

        var before = lower[..match.Index];
        if (Regex.IsMatch(before, @"(,|;|\band\b|\bthen\b)"))
            return false;

        if (pronoun == "it" &&
            (Regex.IsMatch(before.Trim(), @"^(?:(?:and|but)\s+)?(?:will|would|can|could|may|might|should|does|did|is|was|has|had)$") &&
             Regex.IsMatch(lower[(match.Index + match.Length)..], @"^\s+(?:(?:really|likely|still|ever|be|been|going to)\s+)*(?:rain(?:ing|ed)?|snow(?:ing|ed)?|hail(?:ing|ed)?|drizzl(?:e|ing)|sunny|cloudy|windy|cold|hot|warm|late|early)\b") ||
             Regex.IsMatch(before.Trim(), @"^(?:what|which)\s+(?:day|time|date)\s+(?:is|was|will)$")))
            return false;

        if (pronoun is "that" or "this" or "those")
        {
            var next = Regex.Match(lower[(match.Index + match.Length)..], @"^\s*([a-z0-9']+)");
            // "this window / tab / page / app" is the one on screen now (the foreground window),
            // not an entity from earlier turns ("minimize this window" must not minimize the
            // window named three commands ago). "that window" still refers back.
            if (pronoun == "this" && next.Success && _currentThingNouns.Contains(next.Groups[1].Value))
                return false;
            // "delete this folder" is a demonstrative back-reference; "this text" / "that my …" are not.
            if (next.Success && !_pronounFollowers.Contains(next.Groups[1].Value)
                             && !_entityNouns.Contains(next.Groups[1].Value))
                return false;
        }
        return true;
    }

    private static bool ContainsStandaloneWord(string text, string word)
    {
        return ContainsVerb(text, word); // Reuse word-boundary logic
    }

    /// <summary>
    /// Returns true when the pronoun is the first meaningful word in the sentence
    /// AND the very next word is a copula verb.
    /// Examples that return true: "it is already open", "that is fine", "this is not working", "it seems slow".
    /// Examples that return false: "close it", "minimize that", "delete it please".
    /// </summary>
    private static bool IsCopulaConstruction(string lower, string pronoun)
    {
        // Copula verbs that turn the pronoun into a subject rather than an object
        var copulas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "is", "are", "was", "were", "will", "would", "could", "should",
            "has", "have", "had", "seems", "looks", "appears"
        };

        var words = lower.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
            return false;

        // The pronoun must be the very first word
        if (!words[0].Equals(pronoun, StringComparison.OrdinalIgnoreCase))
            return false;

        // The second word must be a copula verb
        return copulas.Contains(words[1]);
    }
    
    private static string ReplaceStandaloneWord(string text, string word, string replacement)
    {
        // Case-insensitive replacement with word boundaries
        var pattern = $@"\b{Regex.Escape(word)}\b";
        return Regex.Replace(text, pattern, _ => replacement, RegexOptions.IgnoreCase);
    }
    
    private string ExpandPluralPronoun(string input, string pronoun, IReadOnlyList<EntityReference> entities)
    {
        // Extract verb from command (e.g., "close them" → "close")
        var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var pronounIndex = Array.FindIndex(words, w => w.Equals(pronoun, StringComparison.OrdinalIgnoreCase));
        
        if (pronounIndex <= 0)
        {
            // Pronoun is first word or not found; cannot extract verb for expansion (NIT-2).
            // Log so this silent non-resolution is observable in diagnostics.
            _logger.LogDebug("[PronounResolver] ExpandPluralPronoun: pronoun '{Pronoun}' is first word or not found in '{Input}'; cannot extract verb, returning original.",
                pronoun, input);
            return input;
        }
        
        var verb = words[pronounIndex - 1];
        
        // Build compound command: "close notepad and close chrome"
        var commands = entities.Select(e => $"{verb} {e.Identifier}");
        return string.Join(" and ", commands);
    }
}
