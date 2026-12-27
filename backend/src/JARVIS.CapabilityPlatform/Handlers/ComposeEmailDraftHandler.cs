using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-COMM-001 — ComposeEmailDraft. Stores a draft only; never sends.</summary>
public sealed class ComposeEmailDraftHandler : CapabilityHandlerBase<ComposeEmailDraftArgs>
{
    private readonly IMemoryWrite _write;

    public ComposeEmailDraftHandler(IMemoryWrite write, ILogger<ComposeEmailDraftHandler> logger)
        : base(logger) => _write = write;

    protected override async Task<CapabilityResult> ExecuteAsync(ComposeEmailDraftArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.To) || string.IsNullOrWhiteSpace(args.Body))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "ComposeEmailDraft requires 'to' and 'body'.");

        var content = $"TO: {args.To}\nSUBJECT: {args.Subject ?? ""}\n\n{args.Body}";
        var result = await _write.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.WorkingMemory,
            Content = content,
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "user:email-draft",
            CorrelationId = CorrelationId.New()
        }, ct);
        sw.Stop();
        return result.Committed
            ? CapabilityResult.Success(new { drafted = true, to = args.To }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, result.FailureDetail ?? "draft failed", sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ComposeEmailDraft,
        Version = SemanticVersion.V1,
        DisplayName = "Compose Email Draft",
        Description = "Saves an email draft locally. Does not send.",
        CategoryCode = "COMM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "COMM.Draft",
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

public sealed record ComposeEmailDraftArgs
{
    public required string To { get; init; }
    public string? Subject { get; init; }
    public required string Body { get; init; }
}
