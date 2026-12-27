namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-VI-01 — Vision Analysis Service
/// Analyzes images using AI Gateway vision models.
/// Supports screenshot analysis, image-based queries, and visual understanding.
/// </summary>
public interface IVisionAnalysis
{
    /// <summary>
    /// Analyze an image with a text query.
    /// </summary>
    /// <param name="imagePath">Path to the image file</param>
    /// <param name="query">Natural language question about the image</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Text description/answer from the AI</returns>
    Task<VisionAnalysisResult> AnalyzeImageAsync(
        string imagePath, 
        string query, 
        CancellationToken ct = default);

    /// <summary>
    /// Analyze multiple images together (e.g., comparing screenshots).
    /// </summary>
    Task<VisionAnalysisResult> AnalyzeImagesAsync(
        IReadOnlyList<string> imagePaths,
        string query,
        CancellationToken ct = default);

    /// <summary>
    /// Analyze image data directly (from memory, base64, etc).
    /// </summary>
    Task<VisionAnalysisResult> AnalyzeImageDataAsync(
        byte[] imageData,
        string mimeType,
        string query,
        CancellationToken ct = default);
}

public sealed record VisionAnalysisResult
{
    public required string Analysis { get; init; }
    public required string ProviderUsed { get; init; }
    public required bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public int TokensUsed { get; init; }
}
