using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// IFC-CP-03 — ICapabilityCompensation
/// Invokes a capability's declared compensating action.
///
/// INVARIANT: Compensation actions are themselves subject to IFC-PT-01 authorization.
///            Compensation is NOT a privileged bypass (Interface Spec §2.7).
/// INVARIANT: A capability with no declared compensation → NotCompensable.
///            Never falsely report success (CAP-FILE-004/CAP-MEM-003 precedent).
/// </summary>
internal sealed class CapabilityCompensationService : ICapabilityCompensation
{
    private readonly ICapabilityRegistry _registry;
    private readonly IInvokeCapability   _invoker;
    private readonly IJarvisLogger       _logger;

    public CapabilityCompensationService(
        ICapabilityRegistry registry,
        IInvokeCapability invoker,
        IJarvisLogger logger)
    {
        _registry = registry;
        _invoker  = invoker;
        _logger   = logger;
    }

    public async Task<CompensationResult> CompensateAsync(
        CapabilityId originalCapabilityId,
        CorrelationId originalCorrelationId,
        AuthorizationToken compensationToken,
        string compensationReason,
        CancellationToken cancellationToken = default)
    {
        if (!_registry.TryGetMetadata(originalCapabilityId, out var meta) || meta is null)
            return CompensationResult.Failure($"Original capability '{originalCapabilityId}' not found.");

        if (!meta.SupportsCompensation || meta.CompensationCapabilityId is null)
        {
            _logger.LogAudit(new AuditEntry
            {
                EventCode           = "CAP-COMPENSATION-NOT-COMPENSABLE",
                CorrelationId       = originalCorrelationId,
                ActorModuleIdentity = ModuleIdentity.CapabilityPlatform,
                CapabilityId        = originalCapabilityId.Value,
                Outcome             = "NotCompensable",
                Detail              = compensationReason,
                Timestamp           = DateTimeOffset.UtcNow,
                IsSecurityRelevant  = false
            });
            return CompensationResult.NotCompensable();
        }

        // Compensation invoked through normal IFC-CP-01 path — same authorization as any other call
        var result = await _invoker.InvokeAsync(
            meta.CompensationCapabilityId.Value,
            new { OriginalCapabilityId = originalCapabilityId.Value, Reason = compensationReason },
            compensationToken,
            originalCorrelationId,
            cancellationToken: cancellationToken);

        return result.Outcome == CapabilityResultOutcome.Success
            ? CompensationResult.Success()
            : CompensationResult.Failure(result.FailureMessage ?? "Compensation capability returned non-success.");
    }
}
