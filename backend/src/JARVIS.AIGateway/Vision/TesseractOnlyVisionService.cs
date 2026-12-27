using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Tesseract-only vision service - lightweight, no heavy dependencies.
/// Formats output as a personal assistant would speak, with intelligence and context.
/// </summary>
public sealed class TesseractOnlyVisionService : IVisionAnalysis
{
    private readonly ITesseractOCR _ocr;
    private readonly ILogger<TesseractOnlyVisionService> _logger;

    public TesseractOnlyVisionService(
        ITesseractOCR ocr,
        ILogger<TesseractOnlyVisionService> logger)
    {
        _ocr = ocr;
        _logger = logger;

        _logger.LogInformation("Tesseract-only vision service initialized (lightweight mode)");
    }

    public async Task<VisionAnalysisResult> AnalyzeImageAsync(
        string imagePath,
        string query,
        CancellationToken ct = default)
    {
        _logger.LogDebug("Analyzing image with Tesseract OCR: {Path}", imagePath);

        try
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

            var analysis = FormatAsAssistantResponse(ocrResult, query);

            _logger.LogInformation("OCR complete: confidence={Confidence:P0}, chars={Length}",
                ocrResult.Confidence, ocrResult.Text.Length);

            return new VisionAnalysisResult
            {
                Success = true,
                Analysis = analysis,
                ProviderUsed = "tesseract-ocr",
                TokensUsed = 0
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tesseract OCR failed");
            return new VisionAnalysisResult
            {
                Success = false,
                Analysis = "I encountered an error while reading your screen. Please try again.",
                ProviderUsed = "tesseract-ocr",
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
                ProviderUsed = "tesseract-ocr",
                ErrorMessage = "No images provided"
            });
        }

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
            $"jarvis_ocr_{Guid.NewGuid()}{format}");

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

    private static string FormatAsAssistantResponse(OCRResult ocr, string query)
    {
        var hasText = !string.IsNullOrWhiteSpace(ocr.Text);

        if (!hasText)
        {
            return BuildNoTextResponse(ocr.Confidence);
        }

        // Intelligent analysis of what you're doing
        var context = AnalyzeUserContext(ocr.Text);
        var cleanedText = CleanAndOrganizeText(ocr.Text);
        
        var response = new StringBuilder();

        // Start like a real assistant - describe what app and what you're doing
        response.AppendLine(BuildPersonalizedGreeting(context, ocr.Confidence));
        response.AppendLine();

        // Describe what the user is actively doing
        var activity = DescribeUserActivity(context, cleanedText);
        if (!string.IsNullOrEmpty(activity))
        {
            response.AppendLine(activity);
            response.AppendLine();
        }

        // Show relevant content based on what they're doing
        response.AppendLine(FormatContentByActivity(context, cleanedText));

        // Offer help or suggestions like a real assistant would
        var suggestion = OfferHelpfulSuggestion(context, ocr);
        if (!string.IsNullOrEmpty(suggestion))
        {
            response.AppendLine();
            response.AppendLine(suggestion);
        }

        return response.ToString();
    }

    /// <summary>
    /// Intelligently analyze what app the user has open and what they're doing
    /// </summary>
    private static UserContext AnalyzeUserContext(string text)
    {
        var lower = text.ToLowerInvariant();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var context = new UserContext
        {
            DetectedApp = DetectApplication(text, lower),
            ContentType = DetectContentType(text, lower, lines),
            Activity = DetectCurrentActivity(text, lower),
            Language = DetectLanguage(text),
            WordCount = text.Split(new[] { ' ', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length
        };

        return context;
    }

    private static string DetectApplication(string text, string lower)
    {
        // Detect IDE/Code Editors
        if (lower.Contains("visual studio") || lower.Contains("vs code") || lower.Contains("vscode"))
            return "Visual Studio Code";
        if (lower.Contains("pycharm") || lower.Contains("jetbrains"))
            return "PyCharm";
        if (lower.Contains("notepad++"))
            return "Notepad++";
        if (Regex.IsMatch(text, @"\.cs\s*-|\.py\s*-|\.js\s*-|\.java\s*-") || lower.Contains("file  edit  view"))
            return "code editor";

        // Detect Browsers
        if (lower.Contains("chrome") || lower.Contains("google") && (lower.Contains("tab") || lower.Contains("browser")))
            return "Chrome browser";
        if (lower.Contains("firefox") || lower.Contains("mozilla"))
            return "Firefox browser";
        if (lower.Contains("edge") || lower.Contains("microsoft edge"))
            return "Edge browser";
        if (lower.Contains("http://") || lower.Contains("https://") || lower.Contains("www."))
            return "web browser";

        // Detect Communication Apps
        if (lower.Contains("whatsapp"))
            return "WhatsApp";
        if (lower.Contains("telegram"))
            return "Telegram";
        if (lower.Contains("discord"))
            return "Discord";
        if (lower.Contains("slack"))
            return "Slack";
        if (lower.Contains("teams") || lower.Contains("microsoft teams"))
            return "Microsoft Teams";

        // Detect Office Apps
        if (lower.Contains("word") || lower.Contains("document") && (lower.Contains("page") || lower.Contains("paragraph")))
            return "Microsoft Word";
        if (lower.Contains("excel") || lower.Contains("spreadsheet") || Regex.IsMatch(lower, @"cell|row \d+|column [a-z]"))
            return "Excel";
        if (lower.Contains("powerpoint") || lower.Contains("slide"))
            return "PowerPoint";
        if (lower.Contains("pdf reader") || lower.Contains("adobe"))
            return "PDF Reader";

        // Detect Terminal/Command Line
        if (lower.Contains("powershell") || lower.Contains("ps>") || lower.Contains("administrator"))
            return "PowerShell";
        if (lower.Contains("cmd") || lower.Contains("command prompt") || lower.Contains("c:\\"))
            return "Command Prompt";
        if (lower.Contains("terminal") || lower.Contains("bash") || lower.Contains("$"))
            return "Terminal";

        // Detect File Explorer
        if (lower.Contains("file explorer") || lower.Contains("this pc") || Regex.IsMatch(lower, @"name\s+date modified\s+type\s+size"))
            return "File Explorer";

        // Detect Email
        if (lower.Contains("inbox") || lower.Contains("from:") || lower.Contains("subject:"))
            return "email client";

        // Detect Settings/System
        if (lower.Contains("settings") && (lower.Contains("windows") || lower.Contains("system")))
            return "Windows Settings";

        return "application";
    }

    private static ContentType DetectContentType(string text, string lower, string[] lines)
    {
        // Code detection - enhanced
        if (Regex.IsMatch(text, @"(function|class|public|private|void|return|if\s*\(|for\s*\(|while\s*\(|\{|\}|;$|import |using |def |var |let |const )"))
            return ContentType.Code;
        if (lower.Contains("namespace") || lower.Contains("console.") || lower.Contains("system."))
            return ContentType.Code;

        // Terminal/Command detection
        if (Regex.IsMatch(lower, @"(ps>|c:\\|>_|[$#]\s)") || lower.Contains("administrator"))
            return ContentType.Terminal;

        // Email detection
        if ((lower.Contains("from:") || lower.Contains("to:") || lower.Contains("subject:")) && lower.Contains("@"))
            return ContentType.Email;

        // Chat/Conversation detection
        if (Regex.IsMatch(text, @":\s*[A-Z]") && lines.Count(l => l.Contains(':')) > lines.Length * 0.3)
            return ContentType.Conversation;
        if (lower.Contains("you:") || lower.Contains("me:") || Regex.IsMatch(lower, @"\d{1,2}:\d{2}\s*(am|pm)"))
            return ContentType.Conversation;

        // List/Menu detection
        if (lines.Count(l => Regex.IsMatch(l.Trim(), @"^[\d•\-*]\s+") || l.Trim().StartsWith("□") || l.Trim().StartsWith("☑")) > lines.Length * 0.4)
            return ContentType.List;

        // Settings/Options detection
        if (lower.Contains("settings") || lower.Contains("preferences") || lower.Contains("options"))
            return ContentType.Settings;

        // Web page detection
        if (lower.Contains("http") || lower.Contains("www.") || (lower.Contains("home") && lower.Contains("about") && lower.Contains("contact")))
            return ContentType.WebPage;

        // Document by default
        return ContentType.Document;
    }

    private static string? DetectCurrentActivity(string text, string lower)
    {
        // Programming activities
        if (lower.Contains("error") || lower.Contains("exception") || lower.Contains("failed"))
            return "debugging code with errors";
        if (lower.Contains("function") && (lower.Contains("void") || lower.Contains("return")))
            return "writing or editing functions";
        if (lower.Contains("class") && (lower.Contains("public") || lower.Contains("private")))
            return "working on class definitions";

        // Communication activities
        if (lower.Contains("typing") || lower.Contains("message"))
            return "composing a message";
        if (Regex.IsMatch(lower, @"(chat|conversation)"))
            return "having a conversation";

        // Browsing activities
        if (lower.Contains("search") || lower.Contains("google"))
            return "searching for information";
        if (lower.Contains("article") || lower.Contains("blog"))
            return "reading an article";

        // File management
        if (lower.Contains("download") || lower.Contains("upload"))
            return "managing files";
        if (Regex.IsMatch(lower, @"copy|paste|cut|delete"))
            return "organizing files";

        // Writing activities
        if (lower.Contains("paragraph") || lower.Contains("chapter"))
            return "writing a document";

        return null; // No specific activity detected
    }

    private static string DetectLanguage(string text)
    {
        // Simple Hindi detection - check for Devanagari characters
        if (Regex.IsMatch(text, @"[\u0900-\u097F]"))
            return "Hindi and English";
        
        return "English";
    }

    private static string BuildPersonalizedGreeting(UserContext context, float confidence)
    {
        var quality = confidence >= 0.85f ? "clearly" : confidence >= 0.65f ? "" : "somewhat";
        var clarity = !string.IsNullOrEmpty(quality) ? $" {quality}" : "";

        // Personalized based on detected app
        return $"You have {context.DetectedApp} open{clarity}. I can see {context.WordCount} words on your screen.";
    }

    private static string? DescribeUserActivity(UserContext context, string cleanedText)
    {
        if (string.IsNullOrEmpty(context.Activity))
        {
            // Generic activity based on content type
            return context.ContentType switch
            {
                ContentType.Code => "Looks like you're working on some code.",
                ContentType.Terminal => "You're working in the command line.",
                ContentType.Conversation => "You're in a chat or conversation.",
                ContentType.Email => "You're reading or composing an email.",
                ContentType.WebPage => "You're browsing a web page.",
                ContentType.Settings => "You're adjusting some settings.",
                ContentType.List => "You're looking at a list of items.",
                ContentType.Document => GetDocumentActivity(cleanedText),
                _ => null
            };
        }

        return $"It looks like you're {context.Activity}.";
    }

    private static string GetDocumentActivity(string text)
    {
        if (text.Length > 500)
            return "You're reading through a longer document.";
        if (text.Length > 200)
            return "You're viewing some text.";
        return "You're reading something.";
    }

    private static string FormatContentByActivity(UserContext context, string cleanedText)
    {
        var formatted = new StringBuilder();

        switch (context.ContentType)
        {
            case ContentType.Code:
                formatted.AppendLine("**The code on your screen:**");
                formatted.AppendLine("```");
                formatted.AppendLine(cleanedText);
                formatted.AppendLine("```");
                break;

            case ContentType.Terminal:
                formatted.AppendLine("**Command line output:**");
                formatted.AppendLine("```");
                formatted.AppendLine(cleanedText);
                formatted.AppendLine("```");
                break;

            case ContentType.Conversation:
                formatted.AppendLine("**Your conversation:**");
                formatted.AppendLine(FormatAsConversation(cleanedText));
                break;

            case ContentType.Email:
                formatted.AppendLine("**Email content:**");
                formatted.AppendLine(FormatAsEmail(cleanedText));
                break;

            case ContentType.List:
                formatted.AppendLine("**Items on your screen:**");
                formatted.AppendLine(FormatAsList(cleanedText));
                break;

            case ContentType.Settings:
                formatted.AppendLine("**Settings visible:**");
                formatted.AppendLine(FormatAsList(cleanedText));
                break;

            case ContentType.WebPage:
                formatted.AppendLine("**Web page content:**");
                formatted.AppendLine(FormatAsDocument(cleanedText));
                break;

            default:
                formatted.AppendLine("**Content:**");
                formatted.AppendLine(FormatAsDocument(cleanedText));
                break;
        }

        return formatted.ToString();
    }

    private static string OfferHelpfulSuggestion(UserContext context, OCRResult ocr)
    {
        var suggestions = new StringBuilder();

        // Suggestions based on what they're doing
        switch (context.ContentType)
        {
            case ContentType.Code when ocr.Text.ToLower().Contains("error"):
                suggestions.AppendLine("💡 I notice there might be an error. Would you like me to help you understand it?");
                break;

            case ContentType.Code when ocr.Words.Count > 50:
                suggestions.AppendLine("💡 That's quite a bit of code. Let me know if you need me to explain any part of it.");
                break;

            case ContentType.Conversation when ocr.Words.Count > 100:
                suggestions.AppendLine("💡 That's an active conversation! Let me know if you need to reference anything specific.");
                break;

            case ContentType.Email:
                suggestions.AppendLine("💡 Need me to summarize this email or help you draft a response?");
                break;

            case ContentType.Document when ocr.Words.Count > 200:
                suggestions.AppendLine("💡 This is quite lengthy. Would you like me to summarize the key points?");
                break;

            case ContentType.List when ocr.Words.Count > 30:
                suggestions.AppendLine("💡 That's a comprehensive list. Let me know if you need help organizing or prioritizing items.");
                break;

            case ContentType.Terminal:
                suggestions.AppendLine("💡 I can see your terminal output. Let me know if you need help with any commands.");
                break;
        }

        // Language hint
        if (context.Language.Contains("Hindi"))
        {
            if (suggestions.Length > 0) suggestions.AppendLine();
            suggestions.Append("📝 I detected both Hindi and English text.");
        }

        // Quality hint
        if (ocr.Confidence < 0.7f)
        {
            if (suggestions.Length > 0) suggestions.AppendLine();
            suggestions.Append("⚠️ Some words might not be perfectly accurate due to image quality.");
        }

        return suggestions.ToString().TrimEnd();
    }

    private static string BuildNoTextResponse(float confidence)
    {
        if (confidence < 0.3f)
        {
            return "I'm having difficulty detecting any readable text on your screen. This might be an image without text, or the text might be too small or unclear for me to read.";
        }

        return "I don't see any readable text on your current screen. It might be showing images, graphics, or the text might be too stylized for me to recognize.";
    }

    private static string CleanAndOrganizeText(string text)
    {
        // Remove excessive whitespace
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        return string.Join("\n", lines);
    }

    private static string FormatAsList(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var formatted = new StringBuilder();
        int itemNumber = 1;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            // Remove existing bullet points/numbers
            trimmed = Regex.Replace(trimmed, @"^[\d•\-*☑□]\s*", "");
            
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                formatted.AppendLine($"  {itemNumber}. {trimmed}");
                itemNumber++;
            }
        }

        return formatted.ToString();
    }

    private static string FormatAsConversation(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var formatted = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Contains(':'))
            {
                formatted.AppendLine($"  {trimmed}");
            }
            else if (!string.IsNullOrWhiteSpace(trimmed))
            {
                formatted.AppendLine($"  {trimmed}");
            }
        }

        return formatted.ToString();
    }

    private static string FormatAsDocument(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var formatted = new StringBuilder();
        var paragraph = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            
            // Check if this looks like a new paragraph/section
            if (trimmed.Length < 50 && paragraph.Length > 0)
            {
                formatted.AppendLine(paragraph.ToString());
                formatted.AppendLine();
                paragraph.Clear();
            }

            if (paragraph.Length > 0)
                paragraph.Append(' ');
            
            paragraph.Append(trimmed);
        }

        if (paragraph.Length > 0)
            formatted.AppendLine(paragraph.ToString());

        return formatted.ToString();
    }

    private static string FormatAsEmail(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var formatted = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            
            // Highlight email headers
            if (Regex.IsMatch(trimmed, @"^(From|To|Subject|Date|Cc|Bcc):", RegexOptions.IgnoreCase))
            {
                formatted.AppendLine($"**{trimmed}**");
            }
            else if (!string.IsNullOrWhiteSpace(trimmed))
            {
                formatted.AppendLine($"  {trimmed}");
            }
        }

        return formatted.ToString();
    }

    private enum ContentType
    {
        Code,
        Terminal,
        Email,
        Conversation,
        List,
        Settings,
        WebPage,
        Document,
        Unknown
    }

    private class UserContext
    {
        public string DetectedApp { get; set; } = "application";
        public ContentType ContentType { get; set; }
        public string? Activity { get; set; }
        public string Language { get; set; } = "English";
        public int WordCount { get; set; }
    }
}
