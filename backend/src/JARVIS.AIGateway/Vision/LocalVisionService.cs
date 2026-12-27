using System.Text;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Local vision analysis service using Tesseract OCR + Ollama LLaVA.
/// Completely offline, unlimited usage, no API costs.
/// 
/// Strategy:
/// 1. Text-focused queries → Use Tesseract OCR (fast, accurate for text)
/// 2. Visual queries → Use LLaVA (understands images, UI, layouts)
/// 3. Hybrid → Try both and combine results
/// </summary>
public sealed class LocalVisionService : IVisionAnalysis
{
    private readonly ITesseractOCR _ocr;
    private readonly IOllamaVision _ollama;
    private readonly ILogger<LocalVisionService> _logger;
    private readonly string _strategy;

    public LocalVisionService(
        ITesseractOCR ocr,
        IOllamaVision ollama,
        string strategy,
        ILogger<LocalVisionService> logger)
    {
        _ocr = ocr;
        _ollama = ollama;
        _strategy = strategy; // "TesseractFirst" | "LLaVAFirst" | "Hybrid"
        _logger = logger;

        _logger.LogInformation("LocalVision initialized: strategy={Strategy}", _strategy);
    }

    public async Task<VisionAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        string query,
        CancellationToken ct = default)
    {
        _logger.LogDebug("AnalyzeImage: path={Path}, query={Query}", imagePath, query);

        // Determine best approach based on query
        var isTextQuery = IsTextFocusedQuery(query);

        // Strategy 1: Text-focused queries → Tesseract
        if (isTextQuery || _strategy == "TesseractFirst")
        {
            _logger.LogDebug("Using Tesseract for text extraction");
            var ocrResult = await _ocr.ExtractTextAsync(imagePath, ct);

            if (ocrResult.Success && ocrResult.Confidence > 0.6f)
            {
                var analysis = FormatOCRResult(ocrResult, query);
                
                _logger.LogInformation("Tesseract OCR successful: confidence={Confidence:P0}, chars={Length}",
                    ocrResult.Confidence, ocrResult.Text.Length);

                return new VisionAnalysisResult
                {
                    Success = true,
                    Analysis = analysis,
                    ProviderUsed = "tesseract-ocr",
                    TokensUsed = 0
                };
            }
            
            _logger.LogDebug("Tesseract confidence low or failed, trying LLaVA");
        }

        // Strategy 2: Visual queries or OCR failed → LLaVA
        if (_strategy != "TesseractOnly")
        {
            try
            {
                // Check if Ollama is available first
                var isAvailable = await _ollama.IsAvailableAsync(ct);
                if (!isAvailable)
                {
                    _logger.LogWarning("Ollama not available, falling back to OCR");
                    return await FallbackToOCR(imagePath, query, ct);
                }

                _logger.LogDebug("Using Ollama LLaVA for image understanding");
                var analysis = await _ollama.AnalyzeImageAsync(imagePath, query, ct);

                _logger.LogInformation("Ollama LLaVA analysis complete: chars={Length}", 
                    analysis.Length);

                return new VisionAnalysisResult
                {
                    Success = true,
                    Analysis = analysis,
                    ProviderUsed = "ollama-llava",
                    TokensUsed = 0 // Local model, no token tracking
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ollama LLaVA failed");
                
                // Strategy 3: Fallback to OCR
                return await FallbackToOCR(imagePath, query, ct);
            }
        }

        // If we get here, both failed or TesseractOnly mode
        return new VisionAnalysisResult
        {
            Success = false,
            Analysis = string.Empty,
            ProviderUsed = "none",
            ErrorMessage = "Vision analysis failed - neither Tesseract nor Ollama succeeded"
        };
    }

    public Task<VisionAnalysisResult> AnalyzeImagesAsync(
        IReadOnlyList<string> imagePaths,
        string query,
        CancellationToken ct = default)
    {
        // For now, analyze first image only
        // TODO: Support multiple images in Ollama
        if (imagePaths.Count == 0)
        {
            return Task.FromResult(new VisionAnalysisResult
            {
                Success = false,
                Analysis = string.Empty,
                ProviderUsed = "none",
                ErrorMessage = "No images provided"
            });
        }

        return AnalyzeImageAsync(imagePaths[0], query, ct);
    }

    public Task<VisionAnalysisResult> AnalyzeImageDataAsync(
        byte[] imageData,
        string mimeType,
        string query,
        CancellationToken ct = default)
    {
        // Save to temp file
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
            File.WriteAllBytes(tempFile, imageData);
            return AnalyzeImageAsync(tempFile, query, ct);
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

    private async Task<VisionAnalysisResult> FallbackToOCR(
        string imagePath, 
        string query, 
        CancellationToken ct)
    {
        _logger.LogInformation("Falling back to Tesseract OCR");
        
        var ocrResult = await _ocr.ExtractTextAsync(imagePath, ct);
        
        if (ocrResult.Success)
        {
            return new VisionAnalysisResult
            {
                Success = true,
                Analysis = FormatOCRResult(ocrResult, query),
                ProviderUsed = "tesseract-ocr-fallback",
                TokensUsed = 0
            };
        }

        return new VisionAnalysisResult
        {
            Success = false,
            Analysis = string.Empty,
            ProviderUsed = "none",
            ErrorMessage = ocrResult.ErrorMessage ?? "Vision analysis failed"
        };
    }

    private static bool IsTextFocusedQuery(string query)
    {
        var textKeywords = new[]
        {
            "read", "text", "words", "written", "says", "content",
            "extract", "transcribe", "ocr", "what does it say",
            "what's written", "show me the text"
        };

        var lower = query.ToLowerInvariant();
        return textKeywords.Any(k => lower.Contains(k));
    }

    private static string FormatOCRResult(OCRResult ocr, string query)
    {
        var sb = new StringBuilder();
        
        // Friendly intro based on confidence
        if (ocr.Confidence >= 0.9f)
            sb.AppendLine("I can clearly read the text on your screen:");
        else if (ocr.Confidence >= 0.7f)
            sb.AppendLine("Here's the text I found on your screen:");
        else
            sb.AppendLine("I found some text (quality may be lower):");

        sb.AppendLine();
        
        // Main text content
        if (!string.IsNullOrWhiteSpace(ocr.Text))
        {
            sb.AppendLine(ocr.Text);
        }
        else
        {
            sb.AppendLine("(No text detected in the image)");
        }

        // Metadata
        sb.AppendLine();
        sb.AppendLine($"───────────────────");
        sb.AppendLine($"📊 Detection confidence: {ocr.Confidence:P0}");
        sb.AppendLine($"📝 Words found: {ocr.Words.Count}");
        
        if (!string.IsNullOrWhiteSpace(ocr.Language))
            sb.AppendLine($"🌐 Language: {ocr.Language}");

        return sb.ToString();
    }
}
