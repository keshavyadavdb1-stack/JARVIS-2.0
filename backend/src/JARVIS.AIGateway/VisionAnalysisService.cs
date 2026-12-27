using System.Text;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway;

/// <summary>
/// IFC-VI-01 implementation — Vision Analysis Service
/// Analyzes images using AI Gateway vision-capable models (Gemini).
/// </summary>
public sealed class VisionAnalysisService : IVisionAnalysis
{
    private readonly IGenerate _aiGateway;
    private readonly ILogger<VisionAnalysisService> _logger;

    public VisionAnalysisService(
        IGenerate aiGateway,
        ILogger<VisionAnalysisService> logger)
    {
        _aiGateway = aiGateway;
        _logger = logger;
    }

    public async Task<VisionAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        string query,
        CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(imagePath))
            {
                return new VisionAnalysisResult
                {
                    Analysis = string.Empty,
                    ProviderUsed = "none",
                    Success = false,
                    ErrorMessage = $"Image file not found: {imagePath}"
                };
            }

            var imageData = await File.ReadAllBytesAsync(imagePath, ct);
            var mimeType = GetMimeType(imagePath);

            return await AnalyzeImageDataAsync(imageData, mimeType, query, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze image: {Path}", imagePath);
            return new VisionAnalysisResult
            {
                Analysis = string.Empty,
                ProviderUsed = "none",
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<VisionAnalysisResult> AnalyzeImagesAsync(
        IReadOnlyList<string> imagePaths,
        string query,
        CancellationToken ct = default)
    {
        try
        {
            var imageContents = new List<ImageContent>();

            foreach (var path in imagePaths)
            {
                if (!File.Exists(path))
                {
                    _logger.LogWarning("Image not found, skipping: {Path}", path);
                    continue;
                }

                var data = await File.ReadAllBytesAsync(path, ct);
                var base64 = Convert.ToBase64String(data);
                var mimeType = GetMimeType(path);

                imageContents.Add(new ImageContent
                {
                    DataBase64 = base64,
                    MimeType = mimeType,
                    Caption = Path.GetFileName(path)
                });
            }

            if (imageContents.Count == 0)
            {
                return new VisionAnalysisResult
                {
                    Analysis = string.Empty,
                    ProviderUsed = "none",
                    Success = false,
                    ErrorMessage = "No valid images found"
                };
            }

            return await AnalyzeWithImagesAsync(imageContents, query, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze multiple images");
            return new VisionAnalysisResult
            {
                Analysis = string.Empty,
                ProviderUsed = "none",
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<VisionAnalysisResult> AnalyzeImageDataAsync(
        byte[] imageData,
        string mimeType,
        string query,
        CancellationToken ct = default)
    {
        try
        {
            var base64 = Convert.ToBase64String(imageData);
            var imageContent = new ImageContent
            {
                DataBase64 = base64,
                MimeType = mimeType
            };

            return await AnalyzeWithImagesAsync([imageContent], query, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to analyze image data");
            return new VisionAnalysisResult
            {
                Analysis = string.Empty,
                ProviderUsed = "none",
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<VisionAnalysisResult> AnalyzeWithImagesAsync(
        IReadOnlyList<ImageContent> images,
        string query,
        CancellationToken ct)
    {
        // Build minimal context package for vision request
        var context = new ContextPackage
        {
            Items = [
                new ContextItem
                {
                    Source = ContextItemSource.CurrentTurn,
                    Sensitivity = PrivacyTier.Sensitive,
                    Content = query,
                    AsOf = DateTimeOffset.UtcNow
                }
            ],
            ExclusionSummary = "",
            Degraded = false,
            TotalTokensUsed = 0,
            CorrelationId = new CorrelationId(Guid.NewGuid())
        };

        var request = new GenerationRequest
        {
            Context = context,
            Modality = GenerationModality.FreeText,
            CorrelationId = context.CorrelationId,
            PrivacyClassification = PrivacyTier.Sensitive,
            Deadline = TimeSpan.FromSeconds(30),
            MaxTokens = 1000,
            StreamingEnabled = false,
            Images = images
        };

        var resultBuilder = new StringBuilder();
        string providerUsed = "unknown";
        int tokensUsed = 0;
        bool hasError = false;
        string? errorMsg = null;

        await foreach (var fragment in _aiGateway.GenerateStreamAsync(request, ct))
        {
            switch (fragment.Kind)
            {
                case GenerationFragmentKind.TextChunk:
                    if (fragment.TextChunk != null)
                        resultBuilder.Append(fragment.TextChunk);
                    break;

                case GenerationFragmentKind.FinalResult:
                    if (fragment.FinalResult != null)
                    {
                        providerUsed = fragment.FinalResult.ProviderUsed;
                        tokensUsed = fragment.FinalResult.TotalTokensConsumed;
                        hasError = fragment.FinalResult.Error != null;
                        errorMsg = fragment.FinalResult.FailureMessage;
                    }
                    break;
            }
        }

        return new VisionAnalysisResult
        {
            Analysis = resultBuilder.ToString(),
            ProviderUsed = providerUsed,
            Success = !hasError && resultBuilder.Length > 0,
            ErrorMessage = errorMsg,
            TokensUsed = tokensUsed
        };
    }

    private static string GetMimeType(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "image/jpeg"  // default fallback
        };
    }
}
