using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// IFC-UN-01 — IRequestClassifier
/// Classifies normalized input: DeterministicCommand / Conversational / ActionableAmbiguous / Ambiguous.
/// Interface Spec §2.4.
///
/// INVARIANT: Stateless instance — no shared mutable state in instance fields.
/// INVARIANT: Classification MAY depend on session-scoped context (e.g., EntityContextStack for pronoun resolution).
///            Same input + same session state → same output. Instance remains thread-safe.
/// INVARIANT: Never throws — unrecognized input = Conversational, not an exception.
/// INVARIANT: Budget ≤10ms on the deterministic path.
/// INVARIANT: Never accesses memory, never executes any action.
/// </summary>
public sealed class RequestClassifier : IRequestClassifier, ICompoundCompiler
{
    private static readonly System.Text.RegularExpressions.Regex FileCollectionCopy = new(
        @"^(?:please\s+)?copy\s+(?:each|every|all)\s+.+?\bfiles?\s+(?:from|in)\s+.+?\s+(?:to|into)\s+\S",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly Regex QuotedArgument = new(
        @"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)", RegexOptions.CultureInvariant);
    private static readonly Regex ActionSeparator = new(
        @"\s*,\s*(?:then\s+)?|\s+(?:and\s+then|and|then|after that)\s+", RegexOptions.CultureInvariant);
    private static readonly Regex OutputReference = new(
        @"\b(?:each\s+(?:found|matching|resulting)\s+\w+|(?:these|those|the)\s+(?:results|readings|matches|output)|" +
        @"(?:that|the)\s+(?:newly created|resulting|new)\s+(?:file|folder|directory))\b",
        RegexOptions.CultureInvariant);

    private readonly ILogger<RequestClassifier> _logger;
    /// <summary>Entity set on a conversational result when the AI providers just failed (F6).</summary>
    public const string AiBudgetExceededEntity = "aiBudgetExceeded";
    public const string AiUnavailableEntity = "aiUnavailable";
    /// <summary>Why no provider answered, for the reply.</summary>
    public const string AiFailureMessageEntity = "aiFailureMessage";

    private readonly AIIntentClassifier? _aiIntent;
    private readonly IEntityContextTracker? _entityContext;
    private readonly PronounResolver? _pronounResolver;
    private readonly IPromptCompiler? _promptCompiler;
    private readonly ISessionFactTopics? _sessionFactTopics;
    private static readonly Regex SessionFactQuestion = new(
        @"^what(?: is|'s) my (?<topic>[\p{L}\p{M}\p{N}][\p{L}\p{M}\p{N} '\-]{0,79})[?.!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Follow-ups about the previous grounded result/answer: route locally to the bounded
    // result-context path instead of spending an AI classification call.
    private static readonly Regex ResultFollowUpCue = new(
        @"\b(?:that|this|the|previous|last|earlier|above|first|second)\s+(?:result|answer|response|reply|reading|comparison|measurement)s?\b" +
        @"|\b(?:previous|last)\s+answer\b" +
        @"|\bwhich\s+one\s+is\s+(?:better|higher|lower|more|less)\b" +
        @"|\bwhy\s+did\s+you\s+say\b" +
        @"|\bwhat\s+was\s+the\s+difference\b" +
        @"|\bhow\s+much\s+(?:more|less|higher|lower)\b" +
        @"|\bshorten\b|\bmore\s+concise\b|\bbrief\b" +
        @"|\bexplain\s+that\b|\bexplain\s+the\s+result\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Informational follow-ups about a previously discussed entity ("what about that file",
    // "tell me more about that folder", "us file ke baare mein batao"). Question/explanation
    // framing only, so an imperative such as "open that folder" is never routed here.
    private static readonly Regex EntityFollowUpCue = new(
        @"^(?:what|which|how|why|when|where|tell\s+me|explain|describe|more\s+about|what\s+about|and\s+what\s+about)\b[^.?!]{0,80}" +
        @"\b(?:that|this|those|these)\s+(?:files?|folders?|director(?:y|ies)|documents?|windows?|apps?|applications?|programs?|reminders?|tabs?|ones?)\b" +
        @"|\b(?:us|is|woh|wo|yeh|ye)\s+(?:files?|folders?|documents?|windows?|apps?|applications?|programs?|reminders?|tabs?)\b[^.?!]*\b(?:baare|bare|batao|bataye|dikhao)\b" +
        @"|\bke\s+baare\s+me(?:in)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A correction/selection about a resolved reference carries no action of its own.
    private static readonly Regex ReferenceCorrectionCue = new(
        @"\b(?:i\s+meant|i\s+mean|meant|matlab)\b|\b(?:no|nahi|nahin)\b[^.!?]{0,24}\b(?:other|meant|mean)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex FolderOpenCue = new(
        @"(?:^|\s)(?:open|kholo|khol|khol\s+do|खोलो|खोल)(?:\s|$|[.?!।])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ContextualReferenceResolver References = new();


    // High-confidence conversational signals — question words as sentence starters
    // IMPORTANT: Avoid patterns that conflict with deterministic commands
    // e.g., "where is" conflicts with "where is my X" system control commands
    private static readonly string[] _questionPrefixes =
    [
        "what ", "what's ", "why ", "how ", "tell me", "explain ", "describe ",
        "can you ", "could you ", "would you ", "help me understand",
        "what is ", "what are ", "who is ", "who was ", "who invented ",
        "when did ", "when was ", "which ",
        "is it ", "is there ", "are there ", "should i ", "will it ", "do you know"
    ];

    /// <summary>An action that depends on a check; the orchestrator evaluates it (<see cref="ConditionalCommand"/>).</summary>
    public const string ConditionalIntent = "ConditionalCommand";

    // Strong action verbs that signal ActionableAmbiguous (NOT in the deterministic set).
    // Checked with word-boundary logic — "make" matches "make a report" but not "remake".
    private static readonly string[] _actionableVerbs =
    [
        "make", "create", "write", "draft", "send", "book", "schedule",
        "summarize", "summarise", "translate", "analyze", "analyse",
        "review", "generate", "compose", "organize", "sort",
        "convert", "format", "calculate", "compare", "plan", "research"
    ];

    // Pure conversational signals — exact or prefix/suffix match
    private static readonly HashSet<string> _conversationalSignals =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "thanks", "thank you", "great", "good job", "nice", "cool",
            "hello", "hi", "hey", "morning", "afternoon", "evening",
            "i see", "okay", "ok", "got it", "understood", "makes sense",
            "sounds good", "perfect", "awesome", "sure", "yes", "no", "nope", "yep"
        };

    // Greetings only when said alone: "remind me tomorrow morning" is a command.
    private static readonly HashSet<string> _timeOfDaySignals =
        new(StringComparer.OrdinalIgnoreCase) { "morning", "afternoon", "evening" };

    public RequestClassifier(
        ILogger<RequestClassifier> logger,
        AIIntentClassifier? aiIntent = null,
        IEntityContextTracker? entityContext = null,
        PronounResolver? pronounResolver = null,
        IPromptCompiler? promptCompiler = null,
        ISessionFactTopics? sessionFactTopics = null)
    {
        _logger = logger;
        _aiIntent = aiIntent;
        _entityContext = entityContext;
        _pronounResolver = pronounResolver;
        _promptCompiler = promptCompiler;
        _sessionFactTopics = sessionFactTopics;
    }

    public ClassificationResult Classify(
        string normalizedText,
        SessionContextReference? sessionContext = null)
    {
        var correlationId = sessionContext?.ActiveTurnCorrelationId
            ?? JARVIS.Contracts.Common.CorrelationId.New();

        return TryClassifyLocal(normalizedText, sessionContext, correlationId, out var text)
            ?? ClassifyUnmatched(text, correlationId);
    }

    /// <summary>
    /// Check if a verb appears as a standalone word — not embedded in another word.
    /// "write" matches "write a report" but not "typewriter" or "rewrite".
    /// </summary>
    private static bool IsStandaloneWord(string lower, string verb)
    {
        int idx = 0;
        while ((idx = lower.IndexOf(verb, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk  = idx == 0 || !char.IsLetter(lower[idx - 1]);
            bool rightOk = idx + verb.Length >= lower.Length ||
                           !char.IsLetter(lower[idx + verb.Length]);
            if (leftOk && rightOk) return true;
            idx += verb.Length;
        }
        return false;
    }

    private static ClassificationResult Result(
        RequestType type,
        JARVIS.Contracts.Common.CorrelationId correlationId,
        double confidence) =>
        new()
        {
            RequestType   = type,
            Confidence    = confidence,
            CorrelationId = correlationId
        };

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    public async Task<ClassificationResult> ClassifyAsync(
        string normalizedText,
        SessionContextReference? sessionContext = null,
        CancellationToken ct = default)
    {
        var correlationId = sessionContext?.ActiveTurnCorrelationId
            ?? JARVIS.Contracts.Common.CorrelationId.New();

        var local = TryClassifyLocal(normalizedText, sessionContext, correlationId, out var text);
        if (local is not null) return local;
        var conditional = CompoundCommandParser.HasConditionalLimit(text);
        var textForAI = text;
        if (_promptCompiler is not null && _aiIntent is not null)
        {
            try
            {
                var compiled = await _promptCompiler.CompileAsync(
                    text, PromptCompilerOperation.IntentClassification, ct);
                if (!string.IsNullOrWhiteSpace(compiled) && compiled != text)
                {
                    textForAI = compiled;
                    _logger.LogDebug("[PromptCompiler] IntentClassification: optimized ({OriginalLen}→{CompiledLen})",
                        text.Length, compiled.Length);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[PromptCompiler] IntentClassification compilation failed, using original");
            }
        }

        // ── 3. AI semantic classification (fallback route) ─────────────────────
        // Runs after deterministic matching to handle naturally phrased commands
        // ("it's too loud", "make my screen easier on the eyes", "close the app
        // I'm not using") that aren't covered by predefined patterns.
        // AI also handles polite phrasings ("can you open Brave?") which the old
        // question-detection logic would have incorrectly blocked.
        if (_aiIntent != null)
        {
            _logger.LogTrace("[RequestClassifier] 🤖 AI-fallback: Trying AI semantic classification...");
            try
            {
                var aiResult = await _aiIntent.ClassifyAsync(textForAI, ct, sessionContext);
                // F6: the providers just failed; answering would try them all again.
                if (aiResult.ProviderUnavailable)
                    return new ClassificationResult
                    {
                        RequestType       = RequestType.Conversational,
                        ExtractedEntities = new Dictionary<string, object>
                        {
                            [aiResult.BudgetExceeded ? AiBudgetExceededEntity : AiUnavailableEntity] = true,
                            [AiFailureMessageEntity] = aiResult.FailureMessage ?? ""
                        },
                        CorrelationId     = correlationId
                    };
                if (conditional && !aiResult.IsConversational && !aiResult.CapabilityId.IsEmpty)
                    return Result(RequestType.ActionableAmbiguous, correlationId, aiResult.Confidence);

                _logger.LogTrace("[RequestClassifier] AI Intent: {IntentName}", aiResult.IntentName ?? "Conversational");
                _logger.LogTrace("[RequestClassifier] AI Confidence: {Confidence:F2}", aiResult.Confidence);
                _logger.LogTrace("[RequestClassifier] AI IsConversational: {IsConv}", aiResult.IsConversational);

                // AI explicitly flagged the input as conversational — do not execute.
                // The intent and args are irrelevant; fall through to downstream logic.
                if (aiResult.IsConversational)
                {
                    _logger.LogTrace("[RequestClassifier] AI says conversational — falling through");
                }
                // High confidence (0.80+) with a valid capability → execute.
                else if (aiResult.Confidence >= 0.80 && !aiResult.CapabilityId.IsEmpty)
                {
                    _logger.LogInformation("[Classify] AI High-Confidence: {Intent} conf={Confidence:F2} for '{Text}'",
                        aiResult.IntentName, aiResult.Confidence, Truncate(text, 50));
                    _logger.LogTrace("[RequestClassifier] ✓✓✓ AI HIGH CONFIDENCE - EXECUTE ✓✓✓");

                    return new ClassificationResult
                    {
                        RequestType       = RequestType.DeterministicCommand,
                        IntentName        = aiResult.IntentName,
                        CapabilityId      = aiResult.CapabilityId,
                        ExtractedEntities = aiResult.ExtractedArgs,
                        Confidence        = aiResult.Confidence,
                        IsAiClassified    = true,
                        CorrelationId     = correlationId
                    };
                }
                // Medium confidence (0.65–0.79) with a valid capability → execute.
                // LOWERED from 0.70 to 0.65 (preserved from original implementation).
                else if (aiResult.Confidence >= 0.65 && !aiResult.CapabilityId.IsEmpty)
                {
                    _logger.LogInformation("[Classify] AI Medium-Confidence: {Intent} conf={Confidence:F2} for '{Text}'",
                        aiResult.IntentName, aiResult.Confidence, Truncate(text, 50));
                    _logger.LogTrace("[RequestClassifier] ⚠️ AI MEDIUM CONFIDENCE - EXECUTE ⚠️");

                    return new ClassificationResult
                    {
                        RequestType       = RequestType.DeterministicCommand,
                        IntentName        = aiResult.IntentName,
                        CapabilityId      = aiResult.CapabilityId,
                        ExtractedEntities = aiResult.ExtractedArgs,
                        Confidence        = aiResult.Confidence,
                        IsAiClassified    = true,
                        CorrelationId     = correlationId
                    };
                }
                // AI returned a confident non-conversational result but the intent
                // name did not map to any registered capability (empty CapabilityId).
                // Do NOT execute an unmapped intent. Fall through to conversational fallback.
                else if (aiResult.Confidence >= 0.65 && aiResult.CapabilityId.IsEmpty && !aiResult.IsConversational)
                {
                    _logger.LogWarning("[Classify] AI intent '{Intent}' not mapped to any registered capability — falling through to conversational",
                        aiResult.IntentName);
                }
                else
                {
                    // Low confidence or other unactionable result.
                    _logger.LogTrace("[RequestClassifier] AI confidence too low — falling through to conversational");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[Classify] AI classification failed — falling through to conversational");
                _logger.LogTrace("[RequestClassifier] ⚠️ AI failed: {{ex.Message}}");
            }
        }
        else
        {
            _logger.LogTrace("[RequestClassifier] AI not available — using conversational fallback");
        }

        return ClassifyUnmatched(text, correlationId);
    }

    private ClassificationResult? TryClassifyLocal(string input, SessionContextReference? sessionContext,
        JARVIS.Contracts.Common.CorrelationId correlationId, out string text)
    {
        text = CompoundCommandParser.NormalizeCommandWhitespace((input ?? string.Empty).Trim());
        text = Regex.Replace(text, @"^(?:(?:hey|okay|ok|wake up) )?jarvis,\s*", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var lower = text.ToLowerInvariant();
        // Empty input
        if (text.Length == 0)
        {
            _logger.LogTrace("[RequestClassifier] Empty input -> Conversational");
            return Result(RequestType.Conversational, correlationId, 1.0);
        }

        // Conversation recall and answer transformations depend on the preceding
        // turns themselves, not on an entity reference stack. Route them locally so
        // they never reach the planner or get a pronoun substituted into them.
        if (ConversationContextPolicy.IsConversationRecall(text)
            || ConversationContextPolicy.IsConversationalTransform(text))
        {
            _logger.LogDebug("[Classify] Context-dependent conversation turn for '{Text}'", Truncate(text, 50));
            return Result(RequestType.Conversational, correlationId, 0.95);
        }

        if (ResultFollowUpCue.IsMatch(text))
        {
            _logger.LogDebug("[Classify] Result-context follow-up for '{Text}'", Truncate(text, 50));
            return Result(RequestType.Conversational, correlationId, 0.95);
        }

        // Discourse markers ("Actually, … instead") are not actions or target words.
        text = CompoundCommandParser.StripDiscourseMarkers(text, out _);
        if (text.Length == 0)
            return Result(RequestType.Conversational, correlationId, 1.0);
        lower = text.ToLowerInvariant();

        // ── Contextual reference (D030) ────────────────────────────────────────
        // Structured referent interpretation for the rest of this turn. A reference that
        // cannot be resolved to one compatible entity gets a targeted clarification only
        // when no existing route classified the request.
        ContextReference? contextReference = null;
        if (sessionContext?.SessionId is not null && _entityContext is not null)
            contextReference = References.Analyze(text, sessionContext.SessionId, _entityContext);

        var referenceText = text;

        // ── Pronoun resolution (FEAT-CTX-001) ────────────────────────────────
        if (sessionContext?.SessionId is not null && _pronounResolver is not null && _entityContext is not null)
        {
            var resolvedText = _pronounResolver.TryResolve(text, sessionContext.SessionId, _entityContext);
            if (resolvedText != text)
            {
                _logger.LogDebug("[Classify] Pronoun resolved: '{Original}' → '{Resolved}'",
                    Truncate(text, 30), Truncate(resolvedText, 30));
                text = resolvedText;
                lower = text.ToLowerInvariant();
            }
        }

        // ── 1. Pure conversational acknowledgements (pre-filter) ─────────────
        // Short social signals ("thanks", "ok", "hi") that are unambiguously
        // conversational are handled before any AI or deterministic call. This
        // avoids a wasted round-trip and prevents greetings from accidentally
        // triggering a capability.
        // NOTE: _questionPrefixes ("can you", "could you", "what", …) are NOT
        // blocked here — polite action requests such as "can you open Brave?"
        // are legitimate commands that AI must evaluate.
        // A sentence that only starts or ends with such a word is still a command when a command
        // pattern matches it: "type hello", "turn up the volume thanks", "play perfect".
        _logger.LogTrace("[RequestClassifier] Checking conversational signals...");
        if (_conversationalSignals.Contains(lower) ||
            (_conversationalSignals.Any(s => !_timeOfDaySignals.Contains(s) &&
                                             (lower.StartsWith(s + " ") || lower.EndsWith(" " + s))) &&
             !ReferenceCorrectionCue.IsMatch(text) &&
             DeterministicCommandMatcher.TryMatch(text, skipNegationPatterns: true) is null))
        {
            _logger.LogTrace("[RequestClassifier] -> Conversational signal detected (pre-filter)");
            return Result(RequestType.Conversational, correlationId, 0.95);
        }

        // Shared request structure: one interpretation of clauses, roles, polarity, ordering and modifiers.
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);

        // "Check whether Notepad is running without opening it": a read-only condition query
        // plus a scoped negative constraint. The constraint never becomes an action.
        var positiveClauses = structure.PositiveClauses;
        if (positiveClauses.Count == 1 && positiveClauses[0].Role == RequestClauseRole.Condition &&
            ConditionalCommand.TryParseConditionQuery(positiveClauses[0].Text) is not null)
        {
            return new ClassificationResult
            {
                RequestType       = RequestType.DeterministicCommand,
                IntentName        = ConditionalIntent,
                CapabilityId      = default(CapabilityId),
                ExtractedEntities = new Dictionary<string, object> { ["requestText"] = positiveClauses[0].Text },
                Confidence        = 0.95,
                CorrelationId     = correlationId
            };
        }

        // "if it is raining, open Calculator": one request with a check in front. It must not be read
        // as its action alone, nor go to a planner that cannot check the condition.
        if (ConditionalCommand.TryParse(text) is not null)
            return Result(RequestType.DeterministicCommand, correlationId, 0.95) with
            {
                IntentName = ConditionalIntent,
                CapabilityId = default(CapabilityId)
            };

        // Structure-driven routing: readings combined with comparison, assessment,
        // explanation, filtering or ranking run the reads on the provider-free local
        // path; the non-executable requirement never becomes an executable step.
        var plannedRequirements = structure.Requirements.Where(requirement => requirement.IsPlannedOperation).ToArray();
        var responseRequirements = structure.Requirements.Where(requirement => requirement.IsResponseRequirement).ToArray();
        if (responseRequirements.Length > 0 && plannedRequirements.Length > 0 &&
            plannedRequirements.All(requirement => requirement.Kind == RequestRequirementKind.Condition ||
                requirement.HandledByCapability || requirement.Match is not null))
        {
            if (structure.HasUnresolvedNegativeConstraint)
                return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);
            var first = plannedRequirements.Select(requirement => requirement.Match).FirstOrDefault(match => match is not null);
            return Result(RequestType.DeterministicCommand, correlationId, 0.95) with
            {
                IntentName = first?.IntentName ?? "CompoundCommand",
                CapabilityId = first?.CapabilityId,
                ExtractedEntities = first?.Entities,
                IsLocalCompound = true
            };
        }

        // A correction/selection about a context reference ("No, I meant the other application")
        // resolves from session context before clause-boundary checks treat a following "I …"
        // segment as a separate clause. It never executes anything and confers no authority.
        if (ReferenceCorrectionCue.IsMatch(text) && contextReference is not null &&
            (contextReference.NeedsClarification || contextReference.Status == ContextReferenceStatus.Resolved))
        {
            if (contextReference.NeedsClarification)
                return ContextualClarificationResult(contextReference, correlationId);
            if (ResolvedReferenceClassification(contextReference, referenceText, correlationId) is { } selected)
                return selected;
        }

        // ── 1.5. Negation handling (pre-AI) ───────────────────────────────────
        // Check for explicit negation patterns BEFORE AI classification to prevent
        // AI from misinterpreting "don't open X" as "open X".
        // Scoped negation applies only when the whole request is one negative clause;
        // mixed requests are handled clause by clause through the shared structure.
        var isCompound = CompoundCommandParser.IsCompoundCommand(text);
        var compound = CompoundCommandParser.TrySplitActionable(text);
        if (!isCompound && !structure.IsCompound && structure.Clauses.Count <= 1)
        {
            var negationMatch = DeterministicCommandMatcher.TryMatchForNegation(text);
            if (negationMatch is not null)
            {
                _logger.LogDebug("[Classify] Negated command detected (pre-AI): {OriginalIntent}",
                    negationMatch.Entities?.GetValueOrDefault("originalIntent") as string ?? "that");
                return new ClassificationResult
                {
                    RequestType       = RequestType.DeterministicCommand,
                    IntentName        = "NegatedCommand",
                    CapabilityId      = default(CapabilityId),
                    ExtractedEntities = negationMatch.Entities,
                    Confidence        = 0.97,
                    CorrelationId     = correlationId
                };
            }
        }

        // A filtered collection requires planning before the ordinary single-file copy matcher.
        if (FileCollectionCopy.IsMatch(text))
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);

        // An imperative that consumes a prior result needs the planner before either
        // a single-intent match or local compound execution drops the dependency.
        if (NeedsOutputPlanning(text))
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);

        if (CompoundCommandParser.ReadFailureInstruction(text) is not null)
        {
            if (CompoundCommandParser.TrySplitActionable(text) is { } controlled &&
                controlled.Segments.Select((segment, index) => CompoundCommandParser.CanRepresentLocally(
                    segment, controlled.Segments.Take(index))).All(known => known))
                return Result(RequestType.DeterministicCommand, correlationId, 0.95) with { IsLocalCompound = true };

            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);
        }

        // ── 2. Deterministic command matching (primary path for known commands) ─
        // Run deterministic matching BEFORE AI to ensure well-known commands with
        // reliable patterns (reminders, volume, windows, apps, etc.) are handled
        // locally without cloud dependency. AI runs as fallback for natural language
        // variations not covered by patterns.
        _logger.LogTrace("[RequestClassifier] Trying deterministic matching...");
        var skipNegation = isCompound || structure.IsCompound || compound is not null;
        var deterministicMatch = DeterministicCommandMatcher.TryMatch(text, skipNegation);
        var conditional = CompoundCommandParser.HasConditionalLimit(text);

        if (conditional && (deterministicMatch is not null || compound is not null))
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);

        // A whole-request match must never swallow the other clauses of a compound request.
        if (compound is not null && (structure.IsCompound || structure.Clauses.Count > 1))
        {
            if (structure.HasUnresolvedNegativeConstraint)
                return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);
            var first = structure.PositiveClauses.Select(clause => clause.Match).FirstOrDefault(match => match is not null);
            // An unclear segment stays a local compound so the orchestrator asks about it
            // without starting the rest; it never reaches a planner or provider.
            return Result(RequestType.DeterministicCommand, correlationId, 0.95) with
            {
                IntentName = first?.IntentName ?? "CompoundCommand",
                CapabilityId = first?.CapabilityId,
                ExtractedEntities = first?.Entities,
                IsLocalCompound = true
            };
        }

        if (structure.HasUnresolvedNegativeConstraint)
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);

        if (compound is null && (CompoundCommandParser.HasExplicitProhibition(text) ||
            CompoundCommandParser.HasUnrepresentedBoundary(text)))
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.95);

        if (deterministicMatch is not null && (compound is null || structure.Clauses.Count <= 1))
        {
            _logger.LogDebug("[Classify] Deterministic matched: {Intent} conf=0.97 for '{Text}'",
                deterministicMatch.IntentName, Truncate(text, 50));
            _logger.LogTrace("[RequestClassifier] ✓✓✓ DETERMINISTIC MATCH FOUND ✓✓✓");

            return new ClassificationResult
            {
                RequestType       = RequestType.DeterministicCommand,
                IntentName        = deterministicMatch.IntentName,
                CapabilityId      = deterministicMatch.CapabilityId,
                ExtractedEntities = deterministicMatch.Entities,
                IsLocalCompound   = compound is not null,
                Confidence        = 0.97,
                CorrelationId     = correlationId
            };
        }

        if (compound is not null)
        {
            var first = structure.PositiveClauses.Select(clause => clause.Match).FirstOrDefault(match => match is not null)
                ?? DeterministicCommandMatcher.TryMatch(compound.Segments[0]);
            return Result(RequestType.DeterministicCommand, correlationId, 0.9) with
            {
                IntentName = first?.IntentName ?? "CompoundCommand",
                CapabilityId = first?.CapabilityId,
                ExtractedEntities = first?.Entities,
                IsLocalCompound = true
            };
        }

        if (!skipNegation && sessionContext is not null && _sessionFactTopics is not null)
        {
            var question = SessionFactQuestion.Match(text);
            var topic = question.Groups["topic"].Value.Trim();
            if (question.Success && _sessionFactTopics.ContainsTopic(sessionContext.SessionId, topic))
                return Result(RequestType.DeterministicCommand, correlationId, 0.97) with
                {
                    IntentName = "RecallMemory",
                    CapabilityId = CapabilityId.RecallMemory,
                    ExtractedEntities = new Dictionary<string, object> { ["query"] = topic, ["sessionNotesOnly"] = true }
                };
        }

        // These forms ask for an explanation in chat. The local command
        // matcher has already had the opportunity to route an action.
        if (!skipNegation && System.Text.RegularExpressions.Regex.IsMatch(lower,
                @"^(?:(?:in one sentence,? )?explain why .+|(?:explain|expand on) (?:that|your (?:answer|response))(?: more (?:simply|clearly|fully))?[.!?]*)$"))
        {
            return Result(RequestType.Conversational, correlationId, 0.95);
        }

        // A resolved reference that no existing route consumed is mapped through the same
        // deterministic matcher after substituting its identity; folder opening uses the
        // existing CAP-SYS-010 folder contract. No new capability and no authority is added.
        if (contextReference is { Status: ContextReferenceStatus.Resolved } &&
            ResolvedReferenceClassification(contextReference, referenceText, correlationId) is { } resolvedReference)
            return resolvedReference;

        // A contextual reference left unresolved after all local routes gets a targeted
        // clarification instead of a generic fallback (no provider call, no dispatch).
        if (contextReference is { NeedsClarification: true })
        {
            _logger.LogDebug("[Classify] Contextual reference {Status} for '{Text}'",
                contextReference.Status, Truncate(text, 50));
            return ContextualClarificationResult(contextReference, correlationId);
        }

        // Informational follow-up about a discussed entity: route locally, no intent classification.
        if (EntityFollowUpCue.IsMatch(text))
        {
            _logger.LogDebug("[Classify] Entity follow-up for '{Text}'", Truncate(text, 50));
            return Result(RequestType.Conversational, correlationId, 0.95);
        }

        return null;
    }

    private static ClassificationResult ContextualClarificationResult(
        ContextReference reference, JARVIS.Contracts.Common.CorrelationId correlationId) => new()
    {
        RequestType       = RequestType.Conversational,
        IntentName        = ContextualClarification.IntentName,
        CapabilityId      = null,
        ExtractedEntities = new Dictionary<string, object>
        {
            [ContextualClarification.QuestionEntity] = ContextualClarification.Question(reference),
            [ContextualClarification.StatusEntity] = reference.Status.ToString(),
            [ContextualClarification.TypeEntity] = ContextualClarification.What(reference.CompatibleTypes),
            [ContextualClarification.CandidatesEntity] =
                reference.Candidates.Select(candidate => candidate.Label).ToArray()
        },
        Confidence        = 0.95,
        CorrelationId     = correlationId
    };

    private static ClassificationResult? ResolvedReferenceClassification(
        ContextReference reference, string referenceText, JARVIS.Contracts.Common.CorrelationId correlationId)
    {
        if (reference.Identifier is not { Length: > 0 } identifier || reference.ResolvedType is not { } type)
            return null;
        var target = type is EntityType.Window or EntityType.Application && System.IO.Path.IsPathRooted(identifier)
            ? System.IO.Path.GetFileName(identifier)
            : identifier;
        if (type == EntityType.Folder && FolderOpenCue.IsMatch(referenceText))
        {
            return new ClassificationResult
            {
                RequestType       = RequestType.DeterministicCommand,
                IntentName        = "IntelligentSystemControl",
                CapabilityId      = CapabilityId.IntelligentSystemControl,
                ExtractedEntities = new Dictionary<string, object> { ["Query"] = "open folder " + identifier },
                Confidence        = 0.95,
                CorrelationId     = correlationId
            };
        }
        var substituted = ReplaceReference(referenceText, reference.ReferentText, target);
        if (substituted is not null && DeterministicCommandMatcher.TryMatch(substituted) is { } match)
        {
            return new ClassificationResult
            {
                RequestType       = RequestType.DeterministicCommand,
                IntentName        = match.IntentName,
                CapabilityId      = match.CapabilityId,
                ExtractedEntities = match.Entities,
                Confidence        = 0.95,
                CorrelationId     = correlationId
            };
        }
        if (!ReferenceCorrectionCue.IsMatch(referenceText)) return null;
        var label = type is EntityType.Window or EntityType.Application or EntityType.File or EntityType.Folder
            ? System.IO.Path.GetFileName(identifier.TrimEnd('\\', '/'))
            : ContextualClarification.What([type]);
        if (string.IsNullOrWhiteSpace(label)) label = ContextualClarification.What([type]);
        return new ClassificationResult
        {
            RequestType       = RequestType.Conversational,
            IntentName        = ContextualResolution.IntentName,
            CapabilityId      = null,
            ExtractedEntities = new Dictionary<string, object>
            {
                [ContextualResolution.LabelEntity] = label,
                [ContextualResolution.TypeEntity] = ContextualClarification.What([type])
            },
            Confidence        = 0.95,
            CorrelationId     = correlationId
        };
    }

    private static string? ReplaceReference(string text, string referent, string replacement)
    {
        if (string.IsNullOrWhiteSpace(referent)) return null;
        var index = text.IndexOf(referent, StringComparison.OrdinalIgnoreCase);
        return index < 0 ? null : text[..index] + replacement + text[(index + referent.Length)..];
    }

    private ClassificationResult ClassifyUnmatched(string text, JARVIS.Contracts.Common.CorrelationId correlationId)
    {
        var lower = text.ToLowerInvariant();
        // ── 4. Question detection ─────────────────────────────────────────────
        // Reached only when both AI and deterministic failed to classify.
        // At this point "can you…" / "could you…" inputs that AI did not map
        // to a capability are treated as conversational.
        _logger.LogTrace("[RequestClassifier] Checking question detection...");
        bool isQuestion = text.EndsWith("?") ||
                          _questionPrefixes.Any(p => lower.StartsWith(p));

        if (isQuestion)
        {
            _logger.LogTrace("[RequestClassifier] -> Question detected (post-AI fallback), returning Conversational");
            return Result(RequestType.Conversational, correlationId, 0.88);
        }

        // ── 5. Actionable verb detection — word-boundary safe ─────────────────
        _logger.LogTrace("[RequestClassifier] Checking actionable verbs...");
        bool hasActionableVerb = _actionableVerbs.Any(v => IsStandaloneWord(lower, v));

        if (hasActionableVerb && text.Length > 10)
        {
            _logger.LogDebug("[Classify] ActionableAmbiguous conf=0.72 for '{Text}'", Truncate(text, 50));
            _logger.LogTrace("[RequestClassifier] -> Actionable verb detected, returning ActionableAmbiguous");
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.72);
        }

        // ── 6. Weak actionable signals — long imperative-style sentences ──────
        _logger.LogTrace("[RequestClassifier] Checking weak actionable signals...");
        bool looksLikeTask = text.Length > 20 &&
                             !lower.Contains(" is ") && !lower.Contains(" are ") &&
                             !lower.Contains(" was ") && !lower.EndsWith(".");

        if (looksLikeTask)
        {
            _logger.LogTrace("[RequestClassifier] -> Weak actionable signal, returning ActionableAmbiguous");
            return Result(RequestType.ActionableAmbiguous, correlationId, 0.55);
        }

        // ── 7. Default: conversational ────────────────────────────────────────
        _logger.LogTrace("[RequestClassifier] -> DEFAULT: Returning Conversational");
        return Result(RequestType.Conversational, correlationId, 0.65);
    }

    // ─────────────────────────────────────────────────────────────────────────────
    // ICompoundCompiler implementation — clean boundary for compound decomposition
    // ─────────────────────────────────────────────────────────────────────────────
    private static bool NeedsOutputPlanning(string text)
    {
        if (YouTubeCommandParser.IsMatch(text) || BrowserCommandParser.IsMatch(text) ||
            ReminderCommandParser.IsCreate(text))
            return false;

        var unquoted = CompoundCommandParser.MaskLiteralArguments(text);
        // Unmarked type commands may refer to a previous output. Keep the legacy check
        // unless an explicit literal marker establishes the text as data.
        if (!Regex.IsMatch(text, @"(?:^|[\s,;])type(?:\s+out)?\s*(?:exactly\s*)?:", RegexOptions.IgnoreCase))
            unquoted = QuotedArgument.Replace(text, " value ").ToLowerInvariant();
        var command = unquoted.StartsWith("please ", StringComparison.Ordinal) ? unquoted[7..].TrimStart() : unquoted;
        return CompoundCommandParser.StartsWithActionVerb(command) &&
            ActionSeparator.Split(command).Skip(1).Any(segment =>
                CompoundCommandParser.StartsWithActionVerb(segment) && OutputReference.IsMatch(segment));
    }

    public async Task<string?> TryCompileForCompoundAsync(string text, CancellationToken ct)
    {
        if (_promptCompiler is null) return null;
        try
        {
            return await _promptCompiler.CompileAsync(text, PromptCompilerOperation.CompoundDecomposition, ct);
        }
        catch { return null; }
    }
}
