using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-MEM-002 — CorrectMemory via IFC-MK-03.</summary>
public sealed class CorrectMemoryHandler : CapabilityHandlerBase<CorrectMemoryArgs>
{
    private readonly IMemoryGovernance _governance;
    private readonly IMemoryRetrieve _retrieve;

    public CorrectMemoryHandler(IMemoryGovernance governance, IMemoryRetrieve retrieve, ILogger<CorrectMemoryHandler> logger)
        : base(logger)
    {
        _governance = governance;
        _retrieve = retrieve;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(CorrectMemoryArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.CorrectedContent))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "CorrectMemory requires 'correctedContent'.");

        var replacement = args.CorrectedContent;
        IReadOnlyList<Guid> ids;
        if (Guid.TryParse(args.RecordId, out var id))
        {
            ids = [id];
        }
        else if (!string.IsNullOrWhiteSpace(args.Query))
        {
            var (outcome, copies) = await MemoryTargetLookup.FindAsync(
                _retrieve, CapabilityId.CorrectMemory.Value, args.Query, args.SessionId, ct);
            if (outcome == MemoryTargetLookup.Outcome.Ambiguous)
                return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                    "I couldn't identify a single saved fact. Please specify the exact memory.");
            if (outcome == MemoryTargetLookup.Outcome.NotFound)
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"No memory found matching '{args.Query}'.");
            var previous = copies[0];
            ids = copies.Select(c => c.RecordId).ToList();
            // A single replacement value keeps the subject of an existing assignment.
            var separator = previous.Content.IndexOf(" is ", StringComparison.OrdinalIgnoreCase);
            if (separator > 0 && (args.ReplaceFactValue == true || !replacement.Trim().Any(char.IsWhiteSpace)))
                replacement = previous.Content[..(separator + 4)] + replacement.Trim();
        }
        else if (string.IsNullOrWhiteSpace(args.RecordId))
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "CorrectMemory requires 'recordId' or 'query'.");
        }
        else
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "CorrectMemory: 'recordId' is not a valid GUID.");
        }

        // Every copy changes, or recall would keep answering with the old value.
        MemoryGovernanceResult? outcomeResult = null;
        int corrected = 0;
        foreach (var target in ids)
        {
            var result = await _governance.CorrectAsync(target, replacement, ct);
            if (result.Complete) { corrected++; continue; }
            if (result.RecordMissing && ids.Count > 1) continue;
            outcomeResult ??= result;
        }
        sw.Stop();
        if (outcomeResult is { PartiallyComplete: true })
            return CapabilityResult.PartialSuccess(outcomeResult.RemainingIndexDescription ?? "cascade incomplete", sw.Elapsed);
        if (corrected == 0)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                outcomeResult?.FailureDetail ?? "correct failed", sw.Elapsed);
        if (outcomeResult is not null)
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                outcomeResult.FailureDetail ?? "correct failed", sw.Elapsed);
        return CapabilityResult.Success(new { recordId = ids[0], corrected = true }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CorrectMemory,
        Version = SemanticVersion.V1,
        DisplayName = "Correct Memory",
        Description = "User-initiated correction; re-embeds the vector index in the same operation (ADR-027/043).",
        CategoryCode = "MEM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "MEM.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CorrectMemoryArgs
{
    public bool? ReplaceFactValue { get; init; }
    public string? RecordId         { get; init; }   // nullable — can resolve via Query
    public string? Query            { get; init; }   // NL fallback requires a unique match
    public required string CorrectedContent { get; init; }
    public Guid?   SessionId        { get; init; }   // scoped by the orchestrator so session notes are reachable
}
