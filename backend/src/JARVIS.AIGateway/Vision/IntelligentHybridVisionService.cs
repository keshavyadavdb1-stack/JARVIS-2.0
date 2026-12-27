using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Intelligent hybrid vision service with quota-aware routing:
/// - Prefers Cloud AI Vision (Gemini) for best results
/// - Tracks daily quota (1,500/day free tier)
/// - Auto-switches to Tesseract OCR when quota exhausted
/// - Auto-resets at midnight UTC to use cloud vision again
/// </summary>
public sealed class IntelligentHybridVisionService : IVisionAnalysis
{
    private readonly ITesseractOCR _ocr;
    private readonly IGenerate _aiGateway;
    private readonly VisionQuotaManager _quotaManager;
    private readonly ILogger<IntelligentHybridVisionService> _logger;

    public IntelligentHybridVisionService(
        ITesseractOCR ocr,
        IGenerate aiGateway,
        VisionQuotaManager quotaManager,
        ILogger<IntelligentHybridVisionService> logger)
    {
        _ocr = ocr;
        _aiGateway = aiGateway;
        _quotaManager = quotaManager;
        _logger = logger;

        var status = _quotaManager.GetStatus();
        _logger.LogInformation(
            "Intelligent hybrid vision initialized: {Used}/{Limit} cloud requests used today, {Remaining} remaining",
            status.Used, status.Limit, status.Remaining);
    }

    public async Task<VisionAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        string query,
        CancellationToken ct = default)
    {
        _logger.LogDebug("Analyzing image with quota-aware routing: {Path}", imagePath);

        try
        {
            // Check quota status first
            var quotaStatus = _quotaManager.GetStatus();
            var canUseCloud = quotaStatus.IsAvailable;

            if (canUseCloud)
            {
                _logger.LogInformation(
                    "Using Cloud AI Vision (Quota: {Remaining}/{Limit} remaining)",
                    quotaStatus.Remaining, quotaStatus.Limit);
                
                var result = await AnalyzeWithAIVision(imagePath, query, ct);
                
                // If successful, record usage
                if (result.Success)
                {
                    _quotaManager.RecordCloudUsage();
                }
                // If quota error, mark as exhausted and fall back to OCR
                else if (result.ErrorMessage?.Contains("quota") == true || 
                         result.ErrorMessage?.Contains("limit") == true ||
                         result.ErrorMessage?.Contains("429") == true)
                {
                    _quotaManager.RecordQuotaExhausted();
                    _logger.LogWarning("Cloud vision quota exhausted, falling back to OCR");
                    return await AnalyzeWithOCR(imagePath, query, ct);
                }
                
                return result;
            }
            else
            {
                var hoursUntilReset = quotaStatus.HoursUntilReset;
                _logger.LogInformation(
                    "Cloud vision quota exhausted. Using offline OCR. Resets in {Hours:F1} hours.",
                    hoursUntilReset);
                
                var result = await AnalyzeWithOCR(imagePath, query, ct);
                
                // Add quota info to response by creating a new result
                return new VisionAnalysisResult
                {
                    Success = result.Success,
                    Analysis = result.Analysis + $"\n\n💡 Using offline mode - Cloud vision resets in {hoursUntilReset:F1} hours.",
                    ProviderUsed = result.ProviderUsed,
                    ErrorMessage = result.ErrorMessage,
                    TokensUsed = result.TokensUsed
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Vision analysis failed");
            return new VisionAnalysisResult
            {
                Success = false,
                Analysis = "I encountered an error while analyzing your screen. Please try again.",
                ProviderUsed = "hybrid-vision",
                ErrorMessage = ex.Message
            };
        }
    }

    public Task<VisionAnalysisResult> AnalyzeImagesAsync(
        IReadOnlyList<string> imagePaths,
        string query,
        CancellationToken ct = default)
    {
        if (imagePaths.Count == 0)
        {
            return Task.FromResult(new VisionAnalysisResult
            {
                Success = false,
                Analysis = "I don't see any images to analyze.",
                ProviderUsed = "hybrid-vision",
                ErrorMessage = "No images provided"
            });
        }

        // For multiple images, use the same quota-aware routing
        return AnalyzeImageAsync(imagePaths[0], query, ct);
    }

    public async Task<VisionAnalysisResult> AnalyzeImageDataAsync(
        byte[] imageData,
        string mimeType,
        string query,
        CancellationToken ct = default)
    {
        var format = mimeType switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            _ => ".png"
        };

        var tempFile = Path.Combine(Path.GetTempPath(),
            $"jarvis_vision_{Guid.NewGuid()}{format}");

        try
        {
            await File.WriteAllBytesAsync(tempFile, imageData, ct);
            return await AnalyzeImageAsync(tempFile, query, ct);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                try { File.Delete(tempFile); }
                catch { /* Best effort cleanup */ }
            }
        }
    }

    /// <summary>
    /// Determines if the query requires AI vision or simple OCR is sufficient
    /// </summary>
    private static bool RequiresIntelligentAnalysis(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true; // Default to AI for general "describe screen"

        var lower = query.ToLowerInvariant();

        // Keywords that indicate need for AI understanding
        var aiKeywords = new[]
        {
            // Analysis & Understanding
            "what", "why", "how", "explain", "understand", "analyze", "analyse",
            "summarize", "summarise", "mean", "interpret", "suggest",
            
            // Questions about content
            "doing", "showing", "see", "looking at", "visible", "displayed",
            "error", "problem", "issue", "wrong", "fix",
            
            // Context & Intelligence
            "help", "tell me", "inform", "describe", "identify", "recognize",
            "detect", "find out", "figure out", "work out",
            
            // Comparison & Evaluation
            "compare", "better", "worse", "should", "recommend", "advice",
            
            // Intent & Action
            "can i", "should i", "need to", "want to", "trying to",
            
            // Specific questions
            "which", "where", "when", "who"
        };

        // Check if query contains AI-requiring keywords
        if (aiKeywords.Any(keyword => lower.Contains(keyword)))
            return true;

        // Pure text extraction keywords (use fast OCR)
        var ocrKeywords = new[]
        {
            "read", "text", "words", "copy", "extract", "show text", "get text"
        };

        // If it's purely about reading text, use OCR
        if (ocrKeywords.Any(keyword => lower.Contains(keyword)) && 
            !lower.Contains("what") && !lower.Contains("explain"))
            return false;

        // Default to AI vision for safety - better to be smart than fast
        return true;
    }

    /// <summary>
    /// Use Gemini Vision AI for intelligent analysis
    /// </summary>
    private async Task<VisionAnalysisResult> AnalyzeWithAIVision(
        string imagePath,
        string query,
        CancellationToken ct)
    {
        try
        {
            // Read image data
            var imageData = await File.ReadAllBytesAsync(imagePath, ct);
            var base64Image = Convert.ToBase64String(imageData);

            // Determine MIME type
            var mimeType = Path.GetExtension(imagePath).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "image/png"
            };

            // Build intelligent prompt for AI
            var systemPrompt = BuildIntelligentPrompt(query);

            // Build context package with the image
            var context = new ContextPackage
            {
                Items = [
                    new ContextItem
                    {
                        Source = ContextItemSource.CurrentTurn,
                        Sensitivity = PrivacyTier.Sensitive,
                        Content = systemPrompt,
                        AsOf = DateTimeOffset.UtcNow
                    }
                ],
                ExclusionSummary = "",
                Degraded = false,
                TotalTokensUsed = 0,
                CorrelationId = new CorrelationId(Guid.NewGuid())
            };

            // Create vision request
            var request = new GenerationRequest
            {
                Context = context,
                Modality = GenerationModality.FreeText,
                CorrelationId = context.CorrelationId,
                PrivacyClassification = PrivacyTier.Sensitive,
                Deadline = TimeSpan.FromSeconds(30),
                MaxTokens = 1000,
                StreamingEnabled = false,
                Images = new List<ImageContent>
                {
                    new ImageContent
                    {
                        DataBase64 = base64Image,
                        MimeType = mimeType
                    }
                }
            };

            // Call AI gateway and collect response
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

            if (hasError || resultBuilder.Length == 0)
            {
                _logger.LogWarning("AI Vision failed, falling back to OCR: {Error}", errorMsg);
                return await AnalyzeWithOCR(imagePath, query, ct);
            }

            return new VisionAnalysisResult
            {
                Success = true,
                Analysis = resultBuilder.ToString(),
                ProviderUsed = $"{providerUsed} (AI vision)",
                TokensUsed = tokensUsed
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI Vision analysis failed, falling back to OCR");
            return await AnalyzeWithOCR(imagePath, query, ct);
        }
    }

    /// <summary>
    /// Use Tesseract OCR for fast text extraction
    /// </summary>
    private async Task<VisionAnalysisResult> AnalyzeWithOCR(
        string imagePath,
        string query,
        CancellationToken ct)
    {
        var ocrResult = await _ocr.ExtractTextAsync(imagePath, ct);

        if (!ocrResult.Success)
        {
            return new VisionAnalysisResult
            {
                Success = false,
                Analysis = "I'm having trouble reading the text from your screen. Could you try taking another screenshot?",
                ProviderUsed = "tesseract-ocr",
                ErrorMessage = ocrResult.ErrorMessage ?? "OCR failed"
            };
        }

        var analysis = FormatOCRResult(ocrResult, query);

        return new VisionAnalysisResult
        {
            Success = true,
            Analysis = analysis,
            ProviderUsed = "tesseract-ocr (fast)",
            TokensUsed = 0
        };
    }

    /// <summary>
    /// Build an intelligent prompt that guides the AI to understand context and provide insights
    /// </summary>
    private static string BuildIntelligentPrompt(string userQuery)
    {
        var promptBuilder = new StringBuilder();

        promptBuilder.AppendLine("You are JARVIS, an intelligent personal assistant with vision capabilities.");
        promptBuilder.AppendLine("An image has been attached to this message.");
        promptBuilder.AppendLine();

        if (string.IsNullOrWhiteSpace(userQuery) || 
            userQuery.ToLowerInvariant().Contains("describe my screen"))
        {
            // General screen analysis
            promptBuilder.AppendLine("Please analyze the attached image and tell me:");
            promptBuilder.AppendLine("1. What application or program is shown");
            promptBuilder.AppendLine("2. What the user is actively doing");
            promptBuilder.AppendLine("3. Key information visible in the image");
            promptBuilder.AppendLine("4. Any helpful observations or suggestions");
            promptBuilder.AppendLine();
            promptBuilder.AppendLine("Respond like a personal assistant who's helping me understand what's in this image.");
        }
        else
        {
            // Specific user query
            promptBuilder.AppendLine($"User question: {userQuery}");
            promptBuilder.AppendLine();
            promptBuilder.AppendLine("Analyze the attached image and answer their question intelligently.");
            promptBuilder.AppendLine("Focus on providing actual insights and information, not just reading text.");
            promptBuilder.AppendLine("Be helpful and contextual in your response.");
        }

        return promptBuilder.ToString();
    }

    /// <summary>
    /// Format OCR results in a simple, readable way
    /// </summary>
    private static string FormatOCRResult(OCRResult ocr, string query)
    {
        if (string.IsNullOrWhiteSpace(ocr.Text))
        {
            return "I don't see any readable text on your screen. It might be showing images, graphics, or the text might be too small.";
        }

        var cleanedText = CleanText(ocr.Text);
        var wordCount = ocr.Words.Count;

        var response = new StringBuilder();
        
        response.AppendLine($"I found {wordCount} words on your screen:");
        response.AppendLine();
        response.AppendLine(cleanedText);

        if (ocr.Confidence < 0.7f)
        {
            response.AppendLine();
            response.AppendLine("⚠️ Note: Some words might not be perfectly accurate due to image quality.");
        }

        return response.ToString();
    }

    private static string CleanText(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        return string.Join("\n", lines);
    }
}
