using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-VI-001 — AnalyzeScreenshot
/// Takes a screenshot and analyzes it using vision AI.
/// User can ask: "what's on my screen?", "describe what you see", etc.
/// </summary>
public sealed class AnalyzeScreenshotHandler : CapabilityHandlerBase<AnalyzeScreenshotArgs>
{
    private readonly IVisionAnalysis _visionAnalysis;

    public static readonly CapabilityMetadata Metadata = new()
    {
        CapabilityId   = CapabilityId.AnalyzeScreenshot,
        Version = SemanticVersion.V1,
        DisplayName    = "Analyze Screenshot",
        Description    = "Captures the screen and analyzes the content using AI vision",
        CategoryCode   = "VI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier       = RiskTier.Low,
        PermissionScope = "SYS.Screen.Read",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(30),
        MaxTimeout = TimeSpan.FromSeconds(60),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Experimental
    };

    public AnalyzeScreenshotHandler(
        IVisionAnalysis visionAnalysis,
        ILogger<AnalyzeScreenshotHandler> logger) : base(logger)
    {
        _visionAnalysis = visionAnalysis;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        AnalyzeScreenshotArgs args,
        CancellationToken ct)
    {
        try
        {
            // Take screenshot first
            var picturePath = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var filename = args.Filename ?? $"jarvis_screen_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            var fullPath = Path.Combine(picturePath, filename);

            // Capture screenshot
            if (System.Windows.Forms.Screen.PrimaryScreen is not { } screen)
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable, "No display is available to capture.");
            using (var bmp = new System.Drawing.Bitmap(screen.Bounds.Width, screen.Bounds.Height))
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
                }
                bmp.Save(fullPath, System.Drawing.Imaging.ImageFormat.Png);
            }

            Logger.LogInformation("Screenshot saved: {Path}", fullPath);

            // Analyze it
            var query = args.Query ?? "Describe what you see in this screenshot in detail.";
            var analysis = await _visionAnalysis.AnalyzeImageAsync(fullPath, query, ct);

            if (!analysis.Success)
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.AIUnavailable,
                    $"Vision analysis failed: {analysis.ErrorMessage}",
                    TimeSpan.Zero);
            }

            return CapabilityResult.Success(new AnalyzeScreenshotResult
            {
                FilePath = fullPath,
                Analysis = analysis.Analysis,
                TokensUsed = analysis.TokensUsed
            });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to analyze screenshot");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Screenshot analysis failed: {ex.Message}",
                TimeSpan.Zero);
        }
    }
}

public sealed record AnalyzeScreenshotArgs
{
    public string? Filename { get; init; }  // Optional custom filename
    public string? Query { get; init; }     // Optional custom query
}

public sealed record AnalyzeScreenshotResult
{
    public required string FilePath { get; init; }
    public required string Analysis { get; init; }
    public int TokensUsed { get; init; }
}
