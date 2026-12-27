using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-AI-002 — GenerateText via IFC-AG-01. Never an execution path.</summary>
public sealed class GenerateTextHandler : CapabilityHandlerBase<GenerateTextArgs>
{
    private readonly IGenerate _generate;

    public GenerateTextHandler(IGenerate generate, ILogger<GenerateTextHandler> logger)
        : base(logger) => _generate = generate;

    protected override async Task<CapabilityResult> ExecuteAsync(GenerateTextArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Prompt))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "GenerateText requires 'prompt'.");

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
                        Content = args.Prompt,
                        AsOf = DateTimeOffset.UtcNow,
                        ProvenanceNote = "user-prompt-untrusted"
                    }
                ],
                ExclusionSummary = "",
                Degraded = false,
                TotalTokensUsed = args.Prompt.Length / 4,
                CorrelationId = corr
            },
            Modality = GenerationModality.FreeText,
            CorrelationId = corr,
            PrivacyClassification = PrivacyTier.Internal,
            Deadline = TimeSpan.FromSeconds(30),
            MaxTokens = args.MaxTokens ?? 600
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
            return CapabilityResult.Failure(CapabilityFailureCause.AIUnavailable, error ?? "No text produced.", sw.Elapsed);
        return CapabilityResult.Success(new { text = final }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.GenerateText,
        Version = SemanticVersion.V1,
        DisplayName = "Generate Text",
        Description = "Generates text through the AI Gateway. Output is never executed.",
        CategoryCode = "AI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "AI.Generate",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(35),
        MaxTimeout = TimeSpan.FromSeconds(50),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record GenerateTextArgs
{
    public required string Prompt { get; init; }
    public int? MaxTokens { get; init; }
}
