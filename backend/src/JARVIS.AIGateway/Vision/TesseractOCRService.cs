using System.Text;
using Microsoft.Extensions.Logging;
using Tesseract;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Tesseract 5 OCR service for extracting text from images.
/// Supports English + Hindi languages.
/// Completely offline - no API calls.
/// </summary>
public interface ITesseractOCR : IDisposable
{
    Task<OCRResult> ExtractTextAsync(string imagePath, CancellationToken ct = default);
    Task<OCRResult> ExtractTextAsync(byte[] imageData, string format, CancellationToken ct = default);
}

public sealed class TesseractOCRService : ITesseractOCR
{
    private readonly string _tessDataPath;
    private readonly string _languages;
    private readonly ILogger<TesseractOCRService> _logger;
    private TesseractEngine? _engine;
    private readonly object _lock = new();

    public TesseractOCRService(
        string tesseractPath,
        string languages,
        ILogger<TesseractOCRService> logger)
    {
        _logger = logger;
        
        // Derive tessdata path from tesseract.exe path
        // C:\Program Files\Tesseract-OCR\tesseract.exe → C:\Program Files\Tesseract-OCR\tessdata
        var tesseractDir = Path.GetDirectoryName(tesseractPath) 
            ?? throw new ArgumentException("Invalid Tesseract path", nameof(tesseractPath));
        _tessDataPath = Path.Combine(tesseractDir, "tessdata");
        
        if (!Directory.Exists(_tessDataPath))
        {
            throw new DirectoryNotFoundException(
                $"Tesseract data directory not found: {_tessDataPath}");
        }
        
        // F25: the default "eng+hin" needs hin.traineddata, which the suggested winget install
        // doesn't include; Tesseract then refuses to start at all. Use the installed subset.
        _languages = InstalledLanguages(languages, _tessDataPath, out var missing);
        if (missing.Count > 0)
            _logger.LogWarning("Tesseract language data missing for {Missing}; using {Languages}",
                string.Join("+", missing), _languages);

        _logger.LogInformation("TesseractOCR initialized: tessdata={TessData}, languages={Languages}", 
            _tessDataPath, _languages);
    }

    /// <summary>
    /// The requested languages ("eng+hin") that have a .traineddata file in <paramref name="tessDataPath"/>.
    /// If none do, the request is returned unchanged so the engine reports the real error.
    /// </summary>
    internal static string InstalledLanguages(string requested, string tessDataPath, out IReadOnlyList<string> missing)
    {
        var all = requested.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var present = all.Where(l => File.Exists(Path.Combine(tessDataPath, l + ".traineddata"))).ToList();
        missing = all.Except(present).ToList();
        return present.Count > 0 ? string.Join("+", present) : requested;
    }

    public async Task<OCRResult> ExtractTextAsync(string imagePath, CancellationToken ct = default)
    {
        if (!File.Exists(imagePath))
        {
            return new OCRResult
            {
                Success = false,
                ErrorMessage = $"Image file not found: {imagePath}"
            };
        }

        return await Task.Run(() => ExtractTextInternal(imagePath), ct);
    }

    public async Task<OCRResult> ExtractTextAsync(byte[] imageData, string format, CancellationToken ct = default)
    {
        // Save to temp file for Tesseract
        var tempFile = Path.Combine(Path.GetTempPath(), $"jarvis_ocr_{Guid.NewGuid()}{format}");
        try
        {
            await File.WriteAllBytesAsync(tempFile, imageData, ct);
            var result = await ExtractTextAsync(tempFile, ct);
            return result;
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    private OCRResult ExtractTextInternal(string imagePath)
    {
        try
        {
            // Lazy initialize engine (thread-safe)
            if (_engine == null)
            {
                lock (_lock)
                {
                    if (_engine == null)
                    {
                        _engine = new TesseractEngine(_tessDataPath, _languages, EngineMode.Default);
                        _logger.LogDebug("Tesseract engine initialized");
                    }
                }
            }

            using var img = Pix.LoadFromFile(imagePath);
            using var page = _engine.Process(img);

            var text = page.GetText();
            var confidence = page.GetMeanConfidence();

            // Extract word-level details with bounding boxes
            var words = new List<OCRWord>();
            using (var iter = page.GetIterator())
            {
                iter.Begin();
                do
                {
                    if (iter.TryGetBoundingBox(PageIteratorLevel.Word, out var bounds))
                    {
                        var word = iter.GetText(PageIteratorLevel.Word);
                        var wordConf = iter.GetConfidence(PageIteratorLevel.Word);
                        
                        if (!string.IsNullOrWhiteSpace(word))
                        {
                            words.Add(new OCRWord
                            {
                                Text = word.Trim(),
                                Confidence = wordConf / 100.0f, // Normalize to 0-1
                                X = bounds.X1,
                                Y = bounds.Y1,
                                Width = bounds.Width,
                                Height = bounds.Height
                            });
                        }
                    }
                } while (iter.Next(PageIteratorLevel.Word));
            }

            var detectedLang = DetectPrimaryLanguage(text);

            _logger.LogDebug("OCR complete: {Words} words, confidence={Confidence:P0}, language={Language}",
                words.Count, confidence, detectedLang);

            return new OCRResult
            {
                Success = true,
                Text = text.Trim(),
                Confidence = confidence,
                Words = words,
                Language = detectedLang,
                ProcessingTimeMs = 0 // Tesseract doesn't provide this directly
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR failed for image: {Path}", imagePath);
            return new OCRResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private static string DetectPrimaryLanguage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "unknown";

        // Simple heuristic: count Devanagari Unicode characters for Hindi
        int devanagariCount = 0;
        int latinCount = 0;

        foreach (char c in text)
        {
            if (c >= 0x0900 && c <= 0x097F) // Devanagari block
                devanagariCount++;
            else if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                latinCount++;
        }

        if (devanagariCount > latinCount * 0.5) // More than 50% of Latin chars
            return "Hindi/Devanagari";
        if (latinCount > 0)
            return "English/Latin";

        return "Mixed/Unknown";
    }

    public void Dispose()
    {
        _engine?.Dispose();
        _engine = null;
    }
}

/// <summary>
/// Result from OCR text extraction
/// </summary>
public sealed record OCRResult
{
    public bool Success { get; init; }
    public string Text { get; init; } = string.Empty;
    public float Confidence { get; init; }
    public List<OCRWord> Words { get; init; } = new();
    public string Language { get; init; } = string.Empty;
    public long ProcessingTimeMs { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Individual word with position and confidence
/// </summary>
public sealed record OCRWord
{
    public required string Text { get; init; }
    public float Confidence { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}
