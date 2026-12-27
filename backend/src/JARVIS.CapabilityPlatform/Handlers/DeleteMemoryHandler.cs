using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-MEM-003 — DeleteMemory via IFC-MK-03 (user-initiated only at this surface).</summary>
public sealed class DeleteMemoryHandler : CapabilityHandlerBase<DeleteMemoryArgs>
{
    private readonly IMemoryGovernance _governance;
    private readonly IMemoryRetrieve _retrieve;

    public DeleteMemoryHandler(IMemoryGovernance governance, IMemoryRetrieve retrieve, ILogger<DeleteMemoryHandler> logger)
        : base(logger)
    {
        _governance = governance;
        _retrieve = retrieve;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(DeleteMemoryArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (args.AllRecords == true)
            return Report(await _governance.DeleteAsync(new MemorySelector { AllRecords = true }, ct), null, sw);

        if (Guid.TryParse(args.RecordId, out var id))
            return Report(await _governance.DeleteAsync(new MemorySelector { RecordId = id }, ct), null, sw);

        if (string.IsNullOrWhiteSpace(args.Query))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "DeleteMemory requires 'recordId', 'query', or allRecords=true.");

        var (outcome, copies) = await MemoryTargetLookup.FindAsync(
            _retrieve, CapabilityId.DeleteMemory.Value, args.Query, args.SessionId, ct);
        if (outcome == MemoryTargetLookup.Outcome.Ambiguous)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "I couldn't identify a single saved fact. Please specify the exact memory.");
        if (outcome == MemoryTargetLookup.Outcome.NotFound)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"No memory found matching '{args.Query}'.");

        // Every copy of the fact goes, or the user would hear it was deleted and then recall it.
        MemoryGovernanceResult? pending = null;
        foreach (var copy in copies)
        {
            var result = await _governance.DeleteAsync(new MemorySelector { RecordId = copy.RecordId }, ct);
            if (result.RecordMissing) continue;   // already gone
            if (!result.Complete) pending ??= result;
        }
        return Report(pending ?? MemoryGovernanceResult.Success(), copies[0].Content, sw);
    }

    private static CapabilityResult Report(MemoryGovernanceResult result, string? deletedContent,
        System.Diagnostics.Stopwatch sw)
    {
        sw.Stop();
        if (result.PartiallyComplete)
            return CapabilityResult.PartialSuccess(
                result.RemainingIndexDescription ?? "cascade incomplete", sw.Elapsed);
        if (result.RecordMissing)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                "That memory doesn't exist or was already deleted.", sw.Elapsed);
        if (!result.Complete)
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                result.FailureDetail ?? "delete failed", sw.Elapsed);

        return CapabilityResult.Success(new
        {
            deleted = true,
            message = deletedContent is null ? "Memory deleted." : $"Deleted memory: \"{deletedContent}\""
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.DeleteMemory,
        Version = SemanticVersion.V1,
        DisplayName = "Delete Memory",
        Description = "User-initiated deletion with cascade-complete semantics (ADR-027).",
        CategoryCode = "MEM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "MEM.Delete",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record DeleteMemoryArgs
{
    public string? RecordId { get; init; }
    public string? Query    { get; init; }   // NL fallback — finds most recent match
    public bool?   AllRecords { get; init; }
    public Guid?   SessionId  { get; init; }   // scoped by the orchestrator so session notes are reachable
}
