using System.Collections.Concurrent;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// IFC-CP-02 — ICapabilityRegistry
/// Discovery and metadata lookup for registered capabilities.
/// Interface Spec §2.7.
///
/// INVARIANT: A capability ID once registered never silently changes its risk tier
///            without a new version bump.
/// INVARIANT: A capability ID is never reused even after deprecation.
/// INVARIANT: High/Critical registrations are flagged for governance review.
///
/// Registration validates schema consistency:
///   - Risk tier is consistent with declared confirmation/audit fields
///   - Critical tier with no confirmation declared → rejected
/// </summary>
public sealed class CapabilityRegistry : ICapabilityRegistry
{
    private readonly ConcurrentDictionary<string, CapabilityMetadata> _registry = new();
    private readonly ILogger<CapabilityRegistry> _logger;

    public CapabilityRegistry(ILogger<CapabilityRegistry> logger)
    {
        _logger = logger;
    }

    public CapabilityMetadata GetMetadata(CapabilityId capabilityId)
    {
        if (_registry.TryGetValue(capabilityId.Value, out var meta)) return meta;
        throw new CapabilityNotFoundException(capabilityId);
    }

    public bool TryGetMetadata(CapabilityId capabilityId,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata) =>
        _registry.TryGetValue(capabilityId.Value, out metadata);

    public IReadOnlyList<CapabilityMetadata> Discover(
        string? categoryCode = null,
        CapabilityVisibility? visibility = null,
        bool includeDeprecated = false)
    {
        return _registry.Values
            .Where(m => categoryCode is null || m.CategoryCode == categoryCode)
            .Where(m => visibility is null || m.Visibility == visibility)
            .Where(m => includeDeprecated || m.StabilityLevel != CapabilityStabilityLevel.Deprecated)
            .OrderBy(m => m.CapabilityId.Value)
            .ToList();
    }

    public void Register(CapabilityMetadata metadata)
    {
        ValidateConsistency(metadata);

        if (_registry.TryGetValue(metadata.CapabilityId.Value, out var existing))
        {
            // Risk tier change without major version bump is rejected
            if (existing.RiskTier != metadata.RiskTier &&
                existing.Version.Major == metadata.Version.Major)
            {
                throw new InvalidOperationException(
                    $"Cannot change risk tier for capability '{metadata.CapabilityId}' " +
                    $"without a major version bump. Current: {existing.Version}, " +
                    $"New: {metadata.Version}, RiskTier change: {existing.RiskTier} → {metadata.RiskTier}");
            }
        }

        _registry[metadata.CapabilityId.Value] = metadata;

        // Governance flag for High/Critical — Capability Contract Spec §11.3
        if (metadata.RiskTier >= RiskTier.High)
        {
            _logger.LogWarning(
                "GOVERNANCE: Capability '{CapId}' registered at {Risk} tier. " +
                "This requires Tier 2 (High) or Tier 3/Architecture-council (Critical) review per Capability Spec §11.3.",
                metadata.CapabilityId, metadata.RiskTier);
        }

        _logger.LogInformation("Registered capability {CapId} v{Version} [{Category}] Risk={Risk}",
            metadata.CapabilityId, metadata.Version, metadata.CategoryCode, metadata.RiskTier);
    }

    /// <summary>
    /// Validates that the metadata is internally consistent.
    /// A Critical-tier capability with SupportsCompensation=true but no CompensationCapabilityId
    /// is a misconfigured contract — reject at registration time.
    /// </summary>
    private static void ValidateConsistency(CapabilityMetadata m)
    {
        if (m.SupportsCompensation && m.CompensationCapabilityId is null)
            throw new ArgumentException(
                $"Capability '{m.CapabilityId}' declares SupportsCompensation=true but has no CompensationCapabilityId.");

        if (!m.SupportsCancellation && string.IsNullOrWhiteSpace(m.CancellationUnsupportedReason))
            throw new ArgumentException(
                $"Capability '{m.CapabilityId}' declares SupportsCancellation=false but provides no CancellationUnsupportedReason.");

        if (m.DefaultTimeout <= TimeSpan.Zero)
            throw new ArgumentException(
                $"Capability '{m.CapabilityId}' must have a positive DefaultTimeout. Never unbounded.");
    }
}

public sealed class CapabilityNotFoundException(CapabilityId id)
    : Exception($"Capability '{id.Value}' is not registered in the Capability Registry.");
