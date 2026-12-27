using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Capabilities;

/// <summary>
/// The machine-checkable registration record for one capability in the Capability Registry (IFC-CP-02).
/// Every registered capability must have a complete, schema-valid instance of this type.
/// Capability Contract Specification §6 Metadata Schema.
/// </summary>
public sealed record CapabilityMetadata
{
    public required CapabilityId CapabilityId { get; init; }

    /// <summary>Semantic version. Breaking changes require a major version bump + deprecation window.</summary>
    public required SemanticVersion Version { get; init; }

    public required string DisplayName { get; init; }
    public required string Description { get; init; }
    public string? OutputSchema { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Type? OutputType { get; init; }

    /// <summary>One of the 20 taxonomy codes from Capability Contract Spec §2.</summary>
    public required string CategoryCode { get; init; }

    /// <summary>Owning module identity. Exactly one owner — never co-owned (ADR-011).</summary>
    public required string OwnerModuleIdentity { get; init; }

    public required RiskTier RiskTier { get; init; }

    /// <summary>
    /// Permission scope string. Must be the narrowest expressible scope.
    /// E.g. "SYS.Audio.Write", "FILE.Read(scope:/Users/Alice/Documents)".
    /// </summary>
    public required string PermissionScope { get; init; }

    public required IdempotencyClass IdempotencyClass { get; init; }

    /// <summary>Default timeout. Never unbounded.</summary>
    public required TimeSpan DefaultTimeout { get; init; }

    public required TimeSpan MaxTimeout { get; init; }

    public required bool SupportsCancellation { get; init; }

    /// <summary>If false, a reason must be documented in CancellationUnsupportedReason.</summary>
    public string? CancellationUnsupportedReason { get; init; }

    public required bool SupportsCompensation { get; init; }

    /// <summary>ID of the capability that undoes this one's effect. Required when SupportsCompensation = true.</summary>
    public CapabilityId? CompensationCapabilityId { get; init; }

    public required bool FullOfflineSupport { get; init; }

    /// <summary>Whether the user can invoke this from chat/voice (User-invocable), from an AI plan (AI-invocable), or internal only.</summary>
    public required CapabilityVisibility Visibility { get; init; }

    public required CapabilityStabilityLevel StabilityLevel { get; init; }

    /// <summary>IDs of other capabilities this one depends on at runtime (e.g. BROW-003 requires an active BROW-001 session).</summary>
    public IReadOnlyList<CapabilityId> RuntimeDependencies { get; init; } = [];

    /// <summary>Specific OS features required (e.g. DDC/CI for brightness control).</summary>
    public IReadOnlyList<string> RequiredOsFeatures { get; init; } = [];

    /// <summary>Null for built-in trusted capabilities. Set for plugin-backed capabilities.</summary>
    public string? RequiredPluginId { get; init; }

    /// <summary>
    /// Optional per-invocation risk assessment for capabilities whose danger depends on their
    /// arguments (e.g. launching an installed app vs. an arbitrary binary). When present, the
    /// policy evaluates the tier this returns for the concrete arguments. The static RiskTier
    /// remains the floor for every consumer that does not evaluate arguments (plans, registry
    /// consistency checks, the plan fingerprint), so it must declare the worst reachable form.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<object, RiskTier>? RiskAssessment { get; init; }

    /// <summary>
    /// Every call needs its own answer, because what it does depends on a target that is only known
    /// at that moment. No session approval is offered and an approved plan does not cover it.
    /// </summary>
    public bool ConfirmEachUse { get; init; }
}

public sealed record SemanticVersion(int Major, int Minor, int Patch)
{
    public static SemanticVersion V1 => new(1, 0, 0);
    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}

public enum CapabilityVisibility
{
    /// <summary>Can be invoked by the user via chat, voice, or UI.</summary>
    UserInvocable,

    /// <summary>Can be referenced in an AI-generated plan (after schema validation).</summary>
    AIInvocable,

    /// <summary>Internal system use only — never exposed to AI or user directly.</summary>
    SystemOnly
}

public enum CapabilityStabilityLevel
{
    Stable,
    Experimental,
    Deprecated
}
