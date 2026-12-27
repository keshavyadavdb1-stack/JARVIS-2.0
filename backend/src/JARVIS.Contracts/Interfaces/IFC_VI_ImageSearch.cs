namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// IFC-VI-02 — Image-Based Search Service
/// Find images similar to a reference image using vision AI.
/// Supports "find images like this" scenarios.
/// </summary>
public interface IImageSearch
{
    /// <summary>
    /// Find images similar to the reference image in the specified directory.
    /// </summary>
    /// <param name="referenceImagePath">Path to the reference image</param>
    /// <param name="searchDirectory">Directory to search in (recursive)</param>
    /// <param name="maxResults">Maximum number of results to return</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of similar images with similarity scores</returns>
    Task<ImageSearchResult> FindSimilarImagesAsync(
        string referenceImagePath,
        string searchDirectory,
        int maxResults = 10,
        CancellationToken ct = default);

    /// <summary>
    /// Search for images matching a text description.
    /// </summary>
    Task<ImageSearchResult> SearchByDescriptionAsync(
        string description,
        string searchDirectory,
        int maxResults = 10,
        CancellationToken ct = default);
}

public sealed record ImageSearchResult
{
    public required IReadOnlyList<SimilarImage> Matches { get; init; }
    public required bool Success { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record SimilarImage
{
    public required string FilePath { get; init; }
    public required double SimilarityScore { get; init; }  // 0.0 to 1.0
    public string? Description { get; init; }
}
