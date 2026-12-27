using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-AI-001 — SummarizeText via IFC-AG-01. Presentation only; never executes.</summary>
public sealed class SummarizeTextHandler : CapabilityHandlerBase<SummarizeTextArgs>
{
    private readonly IGenerate _generate;

    public SummarizeTextHandler(IGenerate generate, ILogger<SummarizeTextHandler> logger)
        : base(logger) => _generate = generate;

    protected override async Task<CapabilityResult> ExecuteAsync(SummarizeTextArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Text))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "SummarizeText requires 'text'.");

        var corr = CorrelationId.New();
        var request = new GenerationRequest
        {
            Context = new ContextPackage
            {
                Items =
                [
                    new ContextItem
                    {
                        Source = ContextItemSource.CurrentTurn,
                        Sensitivity = PrivacyTier.Internal,
                        Content = "Summarize the following text for the user. Do not propose actions.\n\n" + args.Text,
                        AsOf = DateTimeOffset.UtcNow,
                        ProvenanceNote = "user-supplied-untrusted"
                    }
                ],
                ExclusionSummary = "",
                Degraded = false,
                TotalTokensUsed = args.Text.Length / 4,
                CorrelationId = corr
            },
            Modality = GenerationModality.Summarization,
            CorrelationId = corr,
            PrivacyClassification = PrivacyTier.Internal,
            Deadline = TimeSpan.FromSeconds(25),
            MaxTokens = 400
        };

        string? final = null;
        string? error = null;
        await foreach (var frag in _generate.GenerateStreamAsync(request, ct))
        {
            if (frag.Kind == GenerationFragmentKind.FinalResult)
            {
                final = frag.FinalResult?.FullText;
                error = frag.FinalResult?.FailureMessage;
            }
        }
        sw.Stop();
        if (error is not null || final is null)
            return CapabilityResult.Failure(CapabilityFailureCause.AIUnavailable, error ?? "No summary produced.", sw.Elapsed);
        return CapabilityResult.Success(new { summary = final }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SummarizeText,
        Version = SemanticVersion.V1,
        DisplayName = "Summarize Text",
        Description = "Summarizes supplied text through the AI Gateway. Output is presentation-only.",
        CategoryCode = "AI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "AI.Summarize",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(30),
        MaxTimeout = TimeSpan.FromSeconds(45),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record SummarizeTextArgs
{
    public required string Text { get; init; }
}
