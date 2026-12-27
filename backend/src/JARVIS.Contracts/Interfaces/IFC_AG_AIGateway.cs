using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-AG-01 — IGenerate
/// Provider-neutral streaming generation request.
/// AI Gateway handles provider selection, circuit breakers, fallback — caller doesn't care which provider runs.
/// Interface Spec §2.8.
///
/// INVARIANT: Never accesses Memory directly. Receives only the pre-assembled context package from IFC-CS-01.
/// INVARIANT: Provider selection never violates the privacy classification on the context package.
/// </summary>
public interface IGenerate
{
    IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
        GenerationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// IFC-AG-02 — IProviderHealth
/// Current circuit-breaker state per provider.
/// Interface Spec §2.8.
/// </summary>
public interface IProviderHealth
{
    IReadOnlyList<ProviderHealthState> GetAllProviderHealth();
    ProviderHealthState GetProviderHealth(string providerId);
}

/// <summary>
/// IFC-AG-03 — IProposePlan
/// Requests a structured, schema-validated action plan.
/// Feeds into IFC-OK-02 validation — this interface never executes anything.
/// ADR-023 — AI proposals are never authority. Interface Spec §2.8.
/// </summary>
public interface IProposePlan
{
    Task<PlanProposalResult> ProposePlanAsync(
        ContextPackage context,
        IReadOnlyList<CapabilityMetadataSummary> availableCapabilities,
        ActionPlanConstraints constraints,
        ActionPlan? nonAuthoritativeDraftSeed,   // from IFC-UN-02; may be null
        CancellationToken ct = default);
}

// --- Supporting types ---

public sealed record GenerationRequest
{
    public TaskPlanningBudget? PlanningBudget { get; init; }
    public required ContextPackage Context { get; init; }
    public required GenerationModality Modality { get; init; }
    public required CorrelationId CorrelationId { get; init; }
    public required PrivacyTier PrivacyClassification { get; init; }
    public required TimeSpan Deadline { get; init; }
    public int? MaxTokens { get; init; }
    public decimal? CostCeiling { get; init; }
    public bool StreamingEnabled { get; init; } = true;
    public double? Temperature { get; init; }
    
    /// <summary>
    /// Optional image data for multi-modal (vision) requests.
    /// Multiple images supported for comparison/analysis tasks.
    /// </summary>
    public IReadOnlyList<ImageContent>? Images { get; init; }

    /// <summary>
    /// True for machine-read internal tasks (intent classification, fact extraction,
    /// compound decomposition, planning) whose prompt carries all instructions: the gateway
    /// then sends a short system prompt instead of the user-facing assistant persona.
    /// </summary>
    public bool IsInternalTask { get; init; }
}

/// <summary>
/// Represents image data for vision AI requests.
/// </summary>
public sealed record ImageContent
{
    /// <summary>
    /// Base64-encoded image data
    /// </summary>
    public required string DataBase64 { get; init; }
    
    /// <summary>
    /// MIME type (e.g., "image/png", "image/jpeg")
    /// </summary>
    public required string MimeType { get; init; }
    
    /// <summary>
    /// Optional caption or description for the image
    /// </summary>
    public string? Caption { get; init; }
}

public enum GenerationModality { Conversational, StructuredPlan, Summarization, FreeText }

public sealed record GenerationFragment
{
    public required GenerationFragmentKind Kind { get; init; }
    public string? TextChunk { get; init; }
    public GenerationResult? FinalResult { get; init; }
}

public enum GenerationFragmentKind { TextChunk, FinalResult }

public sealed record GenerationResult
{
    public required string FullText { get; init; }
    public required string ProviderUsed { get; init; }
    public required int TotalTokensConsumed { get; init; }
    public bool FallbackOccurred { get; init; }
    public string? FallbackReason { get; init; }
    public AIGatewayError? Error { get; init; }
    /// <summary>When no provider served the request: what each one's reason was.</summary>
    public IReadOnlyList<AIProviderFailure> ProviderFailures { get; init; } = [];
    /// <summary>A plain explanation of <see cref="Error"/> for the user, or null when there is none.</summary>
    public string? FailureMessage => Error is null ? null : AIProviderFailure.Describe(Error, ProviderFailures);
}

public enum AIGatewayError
{
    Unreachable, RateLimited, AuthFailed, ContentPolicyRejected, Timeout,
    AllProvidersUnavailable, Unknown, BudgetExceeded
}

public sealed record ProviderHealthState
{
    public required string ProviderId { get; init; }
    public required CircuitBreakerState State { get; init; }
    public string? LastFailureReason { get; init; }
    public DateTimeOffset? LastFailureTime { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public double SuccessRate { get; init; }
    public double FailureRate { get; init; }
}

public enum CircuitBreakerState { Closed, Open, HalfOpen }

public sealed record PlanProposalResult
{
    public ActionPlan? Plan { get; init; }
    public bool Failed { get; init; }
    public string? FailureReason { get; init; }
    /// <summary>True when no provider answered: <see cref="FailureReason"/> is then written for the user.</summary>
    public bool ProviderUnavailable { get; init; }
    public bool DraftSeedWasUsed { get; init; }
}

public sealed record ActionPlanConstraints
{
    public TaskPlanningBudget? PlanningBudget { get; init; }
    public Func<ActionPlan, string?>? ValidateProposal { get; init; }
    public required int MaxSteps { get; init; }
    public required TimeSpan TimeBudget { get; init; }
    public required int MaxTokens { get; init; }
}

public sealed class TaskPlanningBudget
{
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    private readonly TimeSpan _duration;
    private int _remainingRequests;

    public TaskPlanningBudget(TimeSpan duration, int maxRequests)
    {
        _duration = duration;
        _remainingRequests = maxRequests;
    }

    public TimeSpan Remaining => _duration - System.Diagnostics.Stopwatch.GetElapsedTime(_started);
    public bool TryUseRequest() => Remaining > TimeSpan.Zero &&
        Interlocked.Decrement(ref _remainingRequests) >= 0;
}

public sealed record CapabilityMetadataSummary(string CapabilityId, string DisplayName, string CategoryCode)
{
    /// <summary>Argument contract of the capability's handler (e.g. <c>{path*: string}</c>), when known.</summary>
    public string? ArgumentSchema { get; init; }
    public string? OutputSchema { get; init; }
}
