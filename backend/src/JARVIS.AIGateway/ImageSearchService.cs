using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway;

/// <summary>
/// IFC-VI-02 implementation — Image-Based Search Service
/// Uses vision AI to find similar images or images matching text descriptions.
/// </summary>
public sealed class ImageSearchService : IImageSearch
{
    private readonly IVisionAnalysis _visionAnalysis;
    private readonly ILogger<ImageSearchService> _logger;

    // Common image extensions
    private static readonly string[] ImageExtensions = 
        [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".ico", ".svg"];

    public ImageSearchService(
        IVisionAnalysis visionAnalysis,
        ILogger<ImageSearchService> logger)
    {
        _visionAnalysis = visionAnalysis;
        _logger = logger;
    }

    public async Task<ImageSearchResult> FindSimilarImagesAsync(
        string referenceImagePath,
        string searchDirectory,
        int maxResults = 10,
        CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(referenceImagePath))
            {
                return new ImageSearchResult
                {
                    Matches = [],
                    Success = false,
                    ErrorMessage = $"Reference image not found: {referenceImagePath}"
                };
            }

            if (!Directory.Exists(searchDirectory))
            {
                return new ImageSearchResult
                {
                    Matches = [],
                    Success = false,
                    ErrorMessage = $"Search directory not found: {searchDirectory}"
                };
            }

            // First, analyze the reference image to get its description
            var refAnalysis = await _visionAnalysis.AnalyzeImageAsync(
                referenceImagePath,
                "Describe this image in detail, focusing on key visual elements, colors, objects, and composition.",
                ct);

            if (!refAnalysis.Success)
            {
                return new ImageSearchResult
                {
                    Matches = [],
                    Success = false,
                    ErrorMessage = $"Failed to analyze reference image: {refAnalysis.ErrorMessage}"
                };
            }

            // Find all images in the directory
            var imageFiles = Directory.EnumerateFiles(searchDirectory, "*.*", SearchOption.AllDirectories)
                .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Where(f => !f.Equals(referenceImagePath, StringComparison.OrdinalIgnoreCase))
                .Take(50)  // Limit to avoid excessive API calls
                .ToList();

            _logger.LogInformation("Found {Count} images to compare against reference", imageFiles.Count);

            // Analyze each image and compute similarity
            var matches = new List<SimilarImage>();

            foreach (var imagePath in imageFiles)
            {
                if (ct.IsCancellationRequested)
                    break;

                var analysis = await _visionAnalysis.AnalyzeImageAsync(
                    imagePath,
                    $"Describe this image briefly. Reference description for comparison: {refAnalysis.Analysis}",
                    ct);

                if (analysis.Success)
                {
                    // Simple text similarity heuristic
                    var similarity = ComputeTextSimilarity(refAnalysis.Analysis, analysis.Analysis);

                    matches.Add(new SimilarImage
                    {
                        FilePath = imagePath,
                        SimilarityScore = similarity,
                        Description = analysis.Analysis
                    });
                }
            }

            // Sort by similarity and take top N
            var topMatches = matches
                .OrderByDescending(m => m.SimilarityScore)
                .Take(maxResults)
                .ToList();

            return new ImageSearchResult
            {
                Matches = topMatches,
                Success = true
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search for similar images");
            return new ImageSearchResult
            {
                Matches = [],
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<ImageSearchResult> SearchByDescriptionAsync(
        string description,
        string searchDirectory,
        int maxResults = 10,
        CancellationToken ct = default)
    {
        try
        {
            if (!Directory.Exists(searchDirectory))
            {
                return new ImageSearchResult
                {
                    Matches = [],
                    Success = false,
                    ErrorMessage = $"Search directory not found: {searchDirectory}"
                };
            }

            // Find all images in the directory
            var imageFiles = Directory.EnumerateFiles(searchDirectory, "*.*", SearchOption.AllDirectories)
                .Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .Take(50)  // Limit to avoid excessive API calls
                .ToList();

            _logger.LogInformation("Searching {Count} images for description: {Description}", 
                imageFiles.Count, description);

            var matches = new List<SimilarImage>();

            foreach (var imagePath in imageFiles)
            {
                if (ct.IsCancellationRequested)
                    break;

                var query = $"Does this image match this description? '{description}'. " +
                           "Provide a brief analysis and rate relevance (high/medium/low).";

                var analysis = await _visionAnalysis.AnalyzeImageAsync(imagePath, query, ct);

                if (analysis.Success)
                {
                    // Parse relevance from analysis text
                    var similarity = ExtractRelevanceScore(analysis.Analysis);

                    matches.Add(new SimilarImage
                    {
                        FilePath = imagePath,
                        SimilarityScore = similarity,
                        Description = analysis.Analysis
                    });
                }
            }

            // Sort by similarity and take top N
            var topMatches = matches
                .OrderByDescending(m => m.SimilarityScore)
                .Take(maxResults)
                .ToList();

            return new ImageSearchResult
            {
                Matches = topMatches,
                Success = true
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search images by description");
            return new ImageSearchResult
            {
                Matches = [],
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Compute text similarity between two strings using Jaccard similarity on words.
    /// Returns a score from 0.0 to 1.0.
    /// </summary>
    private static double ComputeTextSimilarity(string text1, string text2)
    {
        var words1 = text1.ToLowerInvariant()
            .Split([' ', ',', '.', '!', '?', ';', ':', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet();

        var words2 = text2.ToLowerInvariant()
            .Split([' ', ',', '.', '!', '?', ';', ':', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet();

        if (words1.Count == 0 || words2.Count == 0)
            return 0.0;

        var intersection = words1.Intersect(words2).Count();
        var union = words1.Union(words2).Count();

        return (double)intersection / union;
    }

    /// <summary>
    /// Extract relevance score from AI analysis text.
    /// Looks for keywords like "high", "medium", "low" relevance.
    /// </summary>
    private static double ExtractRelevanceScore(string analysisText)
    {
        var lowerText = analysisText.ToLowerInvariant();

        if (lowerText.Contains("high relevance") || lowerText.Contains("strongly matches"))
            return 0.9;

        if (lowerText.Contains("medium relevance") || lowerText.Contains("partially matches"))
            return 0.6;

        if (lowerText.Contains("low relevance") || lowerText.Contains("doesn't match"))
            return 0.3;

        // Default: moderate relevance
        return 0.5;
    }
}
