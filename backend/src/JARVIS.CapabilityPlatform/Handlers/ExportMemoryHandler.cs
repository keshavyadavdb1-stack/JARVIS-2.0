using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-MEM-004 — ExportMemory via IFC-MK-03.</summary>
public sealed class ExportMemoryHandler : CapabilityHandlerBase<ExportMemoryArgs>
{
    private readonly IMemoryGovernance _governance;
    private readonly IMemoryRetrieve _retrieve;

    public ExportMemoryHandler(IMemoryGovernance governance, IMemoryRetrieve retrieve, ILogger<ExportMemoryHandler> logger)
        : base(logger)
    {
        _governance = governance;
        _retrieve = retrieve;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(ExportMemoryArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Validation guard: must have at least one selector
        bool hasRecordId = !string.IsNullOrWhiteSpace(args.RecordId);
        bool hasQuery    = !string.IsNullOrWhiteSpace(args.Query);
        bool allRecords  = args.AllRecords == true;

        if (!hasRecordId && !hasQuery && !allRecords)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "ExportMemory requires 'recordId', 'query', or allRecords=true.");

        MemoryExportResult exported;

        if (hasQuery && !hasRecordId && !allRecords)
        {
            // NL query: retrieve matching records then view + export each
            var hits = await _retrieve.RetrieveAsync(new MemoryRetrievalQuery
            {
                RequestingCapabilityId = CapabilityId.ExportMemory.Value,
                Query = args.Query!,
                SensitivityCeiling = PrivacyTier.PrivacyCritical,
                CorrelationId = CorrelationId.New(),
                Deadline = TimeSpan.FromSeconds(3),
                MaxResults = 20
            }, ct);

            if (hits.Candidates.Count == 0)
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"No memory found matching '{args.Query}'.");

            // Collect full records via ViewAsync for each candidate ID
            var allRecordsList = new List<MemoryRecord>();
            foreach (var candidate in hits.Candidates)
            {
                var records = await _governance.ViewAsync(new MemorySelector
                {
                    RecordId = candidate.RecordId,
                    AllRecords = false
                }, ct);
                allRecordsList.AddRange(records);
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(allRecordsList);
            exported = new MemoryExportResult(json, "application/json", DateTimeOffset.UtcNow);
        }
        else
        {
            // Direct export via governance (by recordId or allRecords)
            var selector = new MemorySelector
            {
                RecordId = Guid.TryParse(args.RecordId, out var id) ? id : null,
                AllRecords = allRecords
            };
            exported = await _governance.ExportAsync(selector, ct);
        }

        // Write the export to disk: without a file the user has nothing to keep.
        var target = string.IsNullOrWhiteSpace(args.Path)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JARVIS Exports",
                $"jarvis-memory-{DateTime.Now:yyyyMMdd-HHmmss}.json")
            : args.Path;
        if (!UserProfilePaths.TryResolveUnderProfile(target, out var fullPath, out var pathError))
            return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, pathError!, sw.Elapsed);
        if (Directory.Exists(fullPath))
            fullPath = Path.Combine(fullPath, $"jarvis-memory-{DateTime.Now:yyyyMMdd-HHmmss}.json");

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, exported.Data, ct);

        sw.Stop();
        return CapabilityResult.Success(new
        {
            message = $"Memory exported to {fullPath}",
            path = fullPath,
            contentType = exported.ContentType,
            bytes = exported.Data.Length,
            exportedAt = exported.ExportedAt
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ExportMemory,
        Version = SemanticVersion.V1,
        DisplayName = "Export Memory",
        Description = "Exports selected memory records as JSON (user-initiated).",
        CategoryCode = "MEM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "MEM.Export",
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

public sealed record ExportMemoryArgs
{
    public string? RecordId   { get; init; }
    public string? Query      { get; init; }   // NL fallback — finds matching records
    public bool?   AllRecords { get; init; }
    [System.ComponentModel.Description("file path for the export; default Documents/JARVIS Exports")]
    public string? Path       { get; init; }
}
