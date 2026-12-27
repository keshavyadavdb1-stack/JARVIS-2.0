using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-VI-002 — FindSimilarImages
/// Searches for images similar to a reference image using vision AI.
/// User can say: "find images like this", "search for similar photos", etc.
/// </summary>
public sealed class FindSimilarImagesHandler : CapabilityHandlerBase<FindSimilarImagesArgs>
{
    private readonly IImageSearch _imageSearch;

    public static readonly CapabilityMetadata Metadata = new()
    {
        CapabilityId   = CapabilityId.FindSimilarImages,
        Version = SemanticVersion.V1,
        DisplayName    = "Find Similar Images",
        Description    = "Searches for images similar to a reference image using AI vision",
        CategoryCode   = "VI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier       = RiskTier.Low,
        PermissionScope = "FILE.Read(scope:Pictures)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(60),
        MaxTimeout = TimeSpan.FromMinutes(5),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Experimental
    };

    public FindSimilarImagesHandler(
        IImageSearch imageSearch,
        ILogger<FindSimilarImagesHandler> logger) : base(logger)
    {
        _imageSearch = imageSearch;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        FindSimilarImagesArgs args,
        CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(args.ReferenceImagePath))
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "Reference image path is required",
                    TimeSpan.Zero);
            }

            var searchDir = args.SearchDirectory ?? 
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

            var result = await _imageSearch.FindSimilarImagesAsync(
                args.ReferenceImagePath,
                searchDir,
                args.MaxResults ?? 10,
                ct);

            if (!result.Success)
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.AIUnavailable,
                    $"Image search failed: {result.ErrorMessage}",
                    TimeSpan.Zero);
            }

            return CapabilityResult.Success(new FindSimilarImagesResult
            {
                Matches = result.Matches
                    .Select(m => new SimilarImageInfo
                    {
                        FilePath = m.FilePath,
                        SimilarityScore = m.SimilarityScore,
                        Description = m.Description
                    })
                    .ToList()
            });
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to find similar images");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Image search failed: {ex.Message}",
                TimeSpan.Zero);
        }
    }
}

public sealed record FindSimilarImagesArgs
{
    public required string ReferenceImagePath { get; init; }
    public string? SearchDirectory { get; init; }  // Defaults to Pictures folder
    public int? MaxResults { get; init; }          // Defaults to 10
}

public sealed record FindSimilarImagesResult
{
    public required IReadOnlyList<SimilarImageInfo> Matches { get; init; }
}

public sealed record SimilarImageInfo
{
    public required string FilePath { get; init; }
    public required double SimilarityScore { get; init; }
    public string? Description { get; init; }
}
