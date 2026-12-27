using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-MEM-001 — RecallMemory via IFC-MK-02 only.</summary>
public sealed class RecallMemoryHandler : CapabilityHandlerBase<RecallMemoryArgs>
{
    private readonly IMemoryRetrieve _retrieve;

    public RecallMemoryHandler(IMemoryRetrieve retrieve, ILogger<RecallMemoryHandler> logger)
        : base(logger) => _retrieve = retrieve;

    protected override async Task<CapabilityResult> ExecuteAsync(RecallMemoryArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var effectiveQuery = (args.Query ?? string.Empty).Trim();
        var preferredTypes = new[] { MemoryRecordType.ExplicitPreference, MemoryRecordType.SemanticPersonalMemory, MemoryRecordType.WorkingMemory };
        var result = await _retrieve.RetrieveAsync(new MemoryRetrievalQuery
        {
            RequestingCapabilityId = CapabilityId.RecallMemory.Value,
            Query = effectiveQuery,
            MatchFactTopic = true,
            SessionNotesOnly = args.SessionNotesOnly,
            SessionId = args.SessionId,
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(3),
            MaxResults = Math.Clamp(args.MaxResults ?? 5, 1, 20),
            SourceFilter = preferredTypes
        }, ct);

        sw.Stop();

        return CapabilityResult.Success(new
        {
            items = result.Candidates.Select(c => new
            {
                c.RecordId, c.RecordType, c.Content, c.SensitivityClassification, c.CreatedAt
            }),
            query = effectiveQuery,
            expired = result.HasExpiredMatch,
            isPartial = result.IsPartialSource
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.RecallMemory,
        Version = SemanticVersion.V1,
        DisplayName = "Recall Memory",
        Description = "Retrieves user memory records under the caller sensitivity ceiling.",
        CategoryCode = "MEM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "MEM.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record RecallMemoryArgs
{
    public Guid? SessionId { get; init; }
    public string? Query { get; init; }
    public bool SessionNotesOnly { get; init; }
    public int? MaxResults { get; init; }
}
