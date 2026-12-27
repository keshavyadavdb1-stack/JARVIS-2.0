using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace JARVIS.ContextService;

/// <summary>
/// IFC-CS-01 — IAssembleContext
/// Builds a privacy-filtered, token-budgeted context package for AI requests.
/// THE SOLE enforcement point for context-privacy filtering (ADR-022).
/// Interface Spec §2.9.
///
/// INVARIANT: No item classified CloudExcluded or PrivacyCritical ever appears
///            in a package targeting a cloud provider.
/// INVARIANT: Partial retrieval failure → Degraded=true package, never a hard failure.
/// </summary>
public sealed class ContextAssembler : IAssembleContext
{
    private readonly IMemoryRetrieve _memory;
    private readonly IConversationContextBuilder? _contextBuilder;  // optional — Phase 4
    private readonly ILogger<ContextAssembler> _logger;
    private readonly IMemoryPIIDetector? _pii;
    private readonly IPromptCompiler? _promptCompiler;  // Prompt Compiler v1

    // Rough token estimate: 4 chars ≈ 1 token
    private const int CharsPerToken = 4;
    private static readonly Regex Personalization = new(
        @"\b(?:my preferences|my usual|my favorite|my favourite|based on what you know about me|personalized for me|tailor (?:it|this|the recommendations?) to me|use what you remember about me)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TopicWord = new(@"[\p{L}\p{N}]{3,}", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> NonTopicWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "based", "could", "favorite", "favourite", "give", "have", "know",
        "make", "personalized", "please", "preferences", "recommend", "recommendation",
        "recommendations", "remember", "should", "some", "tailor", "that", "the",
        "this", "usual", "use", "want", "what", "which", "with", "would", "you", "your"
    };

    /// <summary>
    /// Phase 7.1: Now accepts IMemoryRetrieve, which can be ContextualRetriever
    /// for enhanced multi-signal ranking and semantic search.
    /// Prompt Compiler v1: Optional IPromptCompiler for CurrentTurn optimization.
    /// </summary>
    public ContextAssembler(
        IMemoryRetrieve memory,
        ILogger<ContextAssembler> logger,
        IConversationContextBuilder? contextBuilder = null,
        IPromptCompiler? promptCompiler = null,
        IMemoryPIIDetector? pii = null)
    {
        _memory         = memory;
        _logger         = logger;
        _contextBuilder = contextBuilder;
        _promptCompiler = promptCompiler;
        _pii = pii;
    }

    public async Task<ContextPackage> AssembleAsync(
        ContextAssemblyRequest request,
        CancellationToken ct = default)
    {
        var items   = new List<ContextItem>();
        bool degraded = false;
        int tokensUsed = 0;
        int remaining  = request.TokenBudget;

        // ── COMPILATION POINT: CurrentTurn for AI-facing requests ─────────────
        // Compile user input for Conversational and ActionPlanning operations
        // (preserve original for deterministic matching which uses original text)
        string currentUserInputForAI = request.CurrentUserInput ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(currentUserInputForAI) && _promptCompiler is not null)
        {
            var op = request.RequestType switch
            {
                ContextRequestType.Conversational => PromptCompilerOperation.ConversationalChat,
                ContextRequestType.ActionPlanning => PromptCompilerOperation.ActionPlanning,
                _ => (PromptCompilerOperation?)null
            };
            if (op.HasValue)
            {
                try
                {
                    var compiled = await _promptCompiler.CompileAsync(currentUserInputForAI, op.Value, ct);
                    if (!string.IsNullOrWhiteSpace(compiled) && compiled != currentUserInputForAI)
                    {
                        currentUserInputForAI = compiled;
                        _logger.LogDebug("[PromptCompiler] {Op}: optimized ({OriginalLen}→{CompiledLen})",
                            op.Value, request.CurrentUserInput?.Length ?? 0, compiled.Length);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[PromptCompiler] {Op} compilation failed, using original", op.Value);
                }
            }
        }

        // ── Add current user input as the first context item ──────────────────
        if (!string.IsNullOrWhiteSpace(currentUserInputForAI))
        {
            var userInputTokens = (currentUserInputForAI.Length + CharsPerToken - 1) / CharsPerToken;
            items.Add(new ContextItem
            {
                Source      = ContextItemSource.CurrentTurn,
                Sensitivity = PrivacyTier.Sensitive,
                Content     = currentUserInputForAI,
                AsOf        = DateTimeOffset.UtcNow,
                ProvenanceNote = "User input for this turn"
            });
            tokensUsed += userInputTokens;
            remaining  -= userInputTokens;
        }

        // Only turns that reference earlier conversation turns need a transcript.
        // Use a single bounded source tied to the current session.
        if (_contextBuilder is not null
            && (request.RequestType is ContextRequestType.Conversational or ContextRequestType.ActionPlanning)
            && IsAllowedForTarget(PrivacyTier.Sensitive, request.TargetProviderPrivacyTier)
            && remaining > 0 && ConversationContextPolicy.NeedsPriorTurns(request.CurrentUserInput))
        {
            try
            {
                var history = await _contextBuilder.BuildContextAsync(
                    request.SessionId.ToString(), 4, Math.Min(800, remaining * CharsPerToken), ct);
                if (!string.IsNullOrWhiteSpace(history))
                {
                    var cost = (history.Length + CharsPerToken - 1) / CharsPerToken;
                    items.Add(new ContextItem
                    {
                        Source = ContextItemSource.RecentTurns,
                        Sensitivity = PrivacyTier.Sensitive,
                        Content = history,
                        AsOf = DateTimeOffset.UtcNow
                    });
                    tokensUsed += cost;
                    remaining -= cost;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[ContextService] Conversation history retrieval failed");
                degraded = true;
            }
        }

        // A personalization cue grants permission to consider relevant memories.
        // A topic is still required before looking up anything to send.
        var topic = Personalization.Replace(request.CurrentUserInput ?? string.Empty, " ");
        var topicWords = TopicWord.Matches(topic).Select(match => match.Value)
            .Where(word => !NonTopicWords.Contains(word))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (request.RequestType == ContextRequestType.Conversational
            && remaining > 0 && topicWords.Count > 0
            && Personalization.IsMatch(request.CurrentUserInput ?? string.Empty))
        {
            try
            {
                var result = await _memory.RetrieveAsync(new MemoryRetrievalQuery
                {
                    Query = string.Join(" ", topicWords),
                    SensitivityCeiling = request.TargetProviderPrivacyTier,
                    CorrelationId = request.CorrelationId,
                    Deadline = TimeSpan.FromSeconds(1),
                    SourceFilter = [MemoryRecordType.ExplicitPreference, MemoryRecordType.SemanticPersonalMemory],
                    MaxResults = 12
                }, ct);
                degraded |= result.IsPartialSource;
                var budget = Math.Min(remaining, 120);
                var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var record in result.Candidates)
                {
                    if (shared.Count == 2) break;
                    // Quick notes share the historical preference type. Only
                    // learned facts are eligible for automatic personalization.
                    if (record.RecordType is not (MemoryRecordType.ExplicitPreference or MemoryRecordType.SemanticPersonalMemory)
                        || !record.ProvenanceSource.StartsWith("session:", StringComparison.Ordinal)
                        || !record.ProvenanceSource.Contains(":fact:", StringComparison.Ordinal)
                        || !IsAllowedForTarget(record.SensitivityClassification, request.TargetProviderPrivacyTier)
                        || !TopicWord.Matches(record.Content).Any(match => topicWords.Contains(match.Value)))
                        continue;
                    var content = _pii is null ? record.Content : await _pii.RedactPIIAsync(record.Content, ct: ct);
                    var cost = (content.Length + CharsPerToken - 1) / CharsPerToken;
                    if (cost > budget || !shared.Add(content.Trim())) continue;
                    items.Add(new ContextItem
                    {
                        Source = record.RecordType == MemoryRecordType.ExplicitPreference
                            ? ContextItemSource.ExplicitPreference : ContextItemSource.SemanticMemory,
                        Sensitivity = record.SensitivityClassification,
                        Content = content,
                        AsOf = record.LastConfirmedAt
                    });
                    budget -= cost;
                    remaining -= cost;
                    tokensUsed += cost;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[ContextService] Preference retrieval failed");
                degraded = true;
            }
        }

        var excluded = request.TokenBudget - remaining;
        return new ContextPackage
        {
            Items            = items,
            ExclusionSummary = degraded
                ? "Some memory sources were unavailable — context may be incomplete."
                : $"Budget used: {tokensUsed}/{request.TokenBudget} tokens. {excluded} reserved.",
            Degraded         = degraded,
            TotalTokensUsed  = tokensUsed,
            CorrelationId    = request.CorrelationId
        };
    }

    /// <summary>
    /// ADR-022 privacy enforcement.
    /// CloudExcluded and PrivacyCritical content NEVER goes to cloud providers.
    /// </summary>
    private static bool IsAllowedForTarget(PrivacyTier sensitivity, PrivacyTier targetTier) =>
        Enum.IsDefined(sensitivity) && Enum.IsDefined(targetTier) &&
        sensitivity != PrivacyTier.CloudExcluded &&
        sensitivity != PrivacyTier.PrivacyCritical &&
        sensitivity <= targetTier;

}
