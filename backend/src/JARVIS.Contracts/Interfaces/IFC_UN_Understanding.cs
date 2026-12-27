using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-UN-01 — IRequestClassifier
/// Classifies normalized input: DeterministicCommand / Conversational / Ambiguous.
/// Stateless, pure-function style. Budget: ≤10ms local classification.
/// NEVER fails in the exception sense — unrecognized = Conversational or Ambiguous.
/// Interface Spec §2.4.
///
/// INVARIANT: Stateless instance — no shared mutable state in instance fields.
/// INVARIANT: Classification MAY depend on session-scoped context (e.g., EntityContextStack for pronoun resolution).
///            Same input + same session state → same output. Instance remains thread-safe.
/// </summary>
public interface IRequestClassifier
{
    /// <param name="sessionContext">Reference only — classifier reads no memory directly.</param>
    ClassificationResult Classify(string normalizedText, SessionContextReference? sessionContext = null);
    
    /// <summary>
    /// Async version with AI-powered intent recognition fallback.
    /// When deterministic matching fails, uses AI to understand natural language intent.
    /// </summary>
    Task<ClassificationResult> ClassifyAsync(string normalizedText, SessionContextReference? sessionContext = null, CancellationToken ct = default);
}

/// <summary>
/// IFC-UN-02 — IPlanProposalDraft
/// Produces a NON-AUTHORITATIVE plan skeleton for AI-assisted actionable requests.
/// Output is always tagged IsNonAuthoritative = true. Must never be executed directly.
/// Interface Spec §2.4.
/// </summary>
public interface IPlanProposalDraft
{
    ActionPlan? DraftPlan(ClassificationResult classificationResult);
}

public sealed record ClassificationResult
{
    public required RequestType RequestType { get; init; }
    public string? IntentName { get; init; }
    public CapabilityId? CapabilityId { get; init; }
    public bool IsLocalCompound { get; init; }
    public IReadOnlyDictionary<string, object>? ExtractedEntities { get; init; }
    public double Confidence { get; init; }
    /// <summary>True when the capability/arguments came from the AI classifier rather than trusted local patterns.</summary>
    public bool IsAiClassified { get; init; }
    public IReadOnlyList<ClassificationResult>? AlternateCandidates { get; init; }
    public required CorrelationId CorrelationId { get; init; }
}

public sealed record SessionContextReference(Guid SessionId, CorrelationId? ActiveTurnCorrelationId)
{
    public TaskPlanningBudget? PlanningBudget { get; init; }
}

/// <summary>
/// IFC-UN-03 — IPromptCompiler
/// Compiles user instructions into optimized prompts for AI operations.
/// Version 1: Conservative, deterministic transformations only.
/// No semantic rewrites, no intent guessing, no whitespace collapse.
/// Pure function — no side effects, no AI calls, no network, no local LLM.
/// All implementations MUST be deterministic and fast (<5ms p99 target).
/// </summary>
public interface IPromptCompiler
{
    /// <summary>
    /// Compile a raw user instruction for a specific AI operation.
    /// Returns compiled instruction or null to use original unchanged.
    /// </summary>
    /// <param name="rawInstruction">Original user input (whitespace-normalized per existing pipeline)</param>
    /// <param name="operation">Target AI operation type</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Compiled instruction, or null to skip compilation</returns>
    Task<string?> CompileAsync(string rawInstruction, PromptCompilerOperation operation, CancellationToken ct = default);
}

/// <summary>
/// AI operation categories for compilation strategy selection.
/// Version 1: Only these four operations.
/// </summary>
public enum PromptCompilerOperation
{
    /// <summary>AIIntentClassifier — maps input to capability + args (JSON response expected)</summary>
    IntentClassification,

    /// <summary>AICompoundDecomposer — splits compound commands into segments</summary>
    CompoundDecomposition,

    /// <summary>TurnOrchestrator conversational flow — general chat response</summary>
    ConversationalChat,

    /// <summary>TurnOrchestrator actionable flow / IProposePlan — multi-step action plan</summary>
    ActionPlanning
}

/// <summary>
/// Clean abstraction for compound decomposition compilation.
/// Avoids downcasting RequestClassifier to concrete type.
/// </summary>
public interface ICompoundCompiler
{
    Task<string?> TryCompileForCompoundAsync(string text, CancellationToken ct);
}
