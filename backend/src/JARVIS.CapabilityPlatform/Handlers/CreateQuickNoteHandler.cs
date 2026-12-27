using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-PROD-002 — CreateQuickNote via IFC-MK-01.</summary>
public sealed class CreateQuickNoteHandler : CapabilityHandlerBase<CreateQuickNoteArgs>
{
    private readonly IMemoryWrite _write;

    public CreateQuickNoteHandler(IMemoryWrite write, ILogger<CreateQuickNoteHandler> logger)
        : base(logger) => _write = write;

    protected override async Task<CapabilityResult> ExecuteAsync(CreateQuickNoteArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Text))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "CreateQuickNote requires 'text'.");

        if (args.SessionOnly && (args.SessionId is null || args.SessionId == Guid.Empty))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "I need an active session to remember that temporarily.");

        var result = await _write.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = args.Text,
            SessionOnly = args.SessionOnly ? args.SessionId : null,
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "user:quick-note",
            CorrelationId = CorrelationId.New()
        }, ct);
        sw.Stop();
        return result.Committed
            ? CapabilityResult.Success(new { saved = true, sessionOnly = args.SessionOnly }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, result.FailureDetail ?? "write failed", sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CreateQuickNote,
        Version = SemanticVersion.V1,
        DisplayName = "Create Quick Note",
        Description = "Stores a short user note in memory.",
        CategoryCode = "PROD",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "PROD.Write",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.DeleteMemory,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CreateQuickNoteArgs
{
    public bool SessionOnly { get; init; }
    public Guid? SessionId { get; init; }
    public required string Text { get; init; }
}
