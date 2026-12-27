using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging;

namespace JARVIS.Understanding;

/// <summary>
/// AI-powered compound command decomposition for natural language patterns
/// that deterministic parsing cannot handle.
/// 
/// Phase 2 of ADR-041: Provides intelligent fallback when regex-based TrySplit()
/// returns null. Uses AI to decompose commands like:
/// - "please open chrome and then navigate to google"
/// - "could you take a screenshot and email it to john"
/// - "launch notepad then maximize the window please"
/// 
/// Budget: ~500ms with timeout. Confidence threshold ≥0.85 for acceptance.
/// </summary>
public sealed class AICompoundDecomposer
{
    private readonly IGenerate _aiGateway;
    private readonly ILogger<AICompoundDecomposer> _logger;
    private readonly TimeSpan _timeout;
    private const double MinConfidence = 0.85;

    public AICompoundDecomposer(
        IGenerate aiGateway,
        ILogger<AICompoundDecomposer> logger,
        TimeSpan? timeout = null)
    {
        _aiGateway = aiGateway ?? throw new ArgumentNullException(nameof(aiGateway));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeout = timeout ?? TimeSpan.FromMilliseconds(500);

        _logger.LogInformation("[AICompoundDecomposer] Initialized (timeout: {Timeout}ms)", 
            _timeout.TotalMilliseconds);
    }

    /// <summary>
    /// Attempts to decompose a command into sequential segments using AI.
    /// Returns null if:
    /// - Not a compound command
    /// - Confidence below threshold (0.85)
    /// - Timeout exceeded
    /// - AI call fails
    /// </summary>
    public async Task<AIDecompositionResult?> TryDecomposeAsync(
        string text,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(_timeout);

            _logger.LogDebug("[AICompound] Analyzing: '{Text}'", text);

            var prompt = BuildPrompt(text);
            var corr = CorrelationId.New();

            var request = new GenerationRequest
            {
                Context = new ContextPackage
                {
                    Items =
                    [
                        new ContextItem
                        {
                            Source = ContextItemSource.CurrentTurn,
                            Sensitivity = PrivacyTier.Internal,
                            Content = prompt,
                            AsOf = DateTimeOffset.UtcNow,
                            ProvenanceNote = "compound-command-decomposition"
                        }
                    ],
                    ExclusionSummary = "",
                    Degraded = false,
                    TotalTokensUsed = prompt.Length / 4,
                    CorrelationId = corr
                },
                Modality = GenerationModality.FreeText,
                CorrelationId = corr,
                PrivacyClassification = PrivacyTier.Internal,
                Deadline = _timeout,
                MaxTokens = 300,
                StreamingEnabled = false,
                IsInternalTask = true
            };

            var responseBuilder = new StringBuilder();
            await foreach (var fragment in _aiGateway.GenerateStreamAsync(request, timeoutCts.Token))
            {
                if (fragment.Kind == GenerationFragmentKind.TextChunk && fragment.TextChunk != null)
                {
                    responseBuilder.Append(fragment.TextChunk);
                }
                else if (fragment.Kind == GenerationFragmentKind.FinalResult && fragment.FinalResult != null)
                {
                    if (fragment.FinalResult.Error is not null) return null;
                    if (responseBuilder.Length == 0)
                    {
                        responseBuilder.Append(fragment.FinalResult.FullText);
                    }
                    break;
                }
            }

            var response = responseBuilder.ToString();

            var result = ParseResponse(response);

            if (result != null)
            {
                _logger.LogInformation(
                    "[AICompound] Decomposed into {Count} segments (confidence: {Confidence:F2}): {Segments}",
                    result.Segments.Length,
                    result.Confidence,
                    string.Join(" | ", result.Segments));
            }
            else
            {
                _logger.LogDebug("[AICompound] Not a compound command or confidence too low");
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // User cancelled - propagate
            throw;
        }
        catch (OperationCanceledException)
        {
            // Timeout exceeded
            _logger.LogWarning("[AICompound] Timeout exceeded ({Timeout}ms) analyzing: '{Text}'",
                _timeout.TotalMilliseconds, text);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[AICompound] AI decomposition failed for: '{Text}'", text);
            return null;
        }
    }

    private string BuildPrompt(string userInput)
    {
        return $@"You are analyzing if a user command contains multiple sequential actions.

Input: ""{userInput}""

Analyze if this contains 2-5 distinct actions to perform in sequence.

Guidelines:
- Commands like ""open chrome and go to google"" ARE compound (2 actions)
- Commands like ""open chrome"" are NOT compound (1 action)
- Commands like ""play some music"" are NOT compound (1 action)
- Commands with polite wrappers like ""please"" or ""could you"" may still be compound
- Only identify as compound if there are MULTIPLE distinct executable actions

Respond ONLY with valid JSON in this exact format:
{{{{
  ""is_compound"": true or false,
  ""segments"": [""action 1"", ""action 2""],
  ""coordination_type"": ""and"" or ""then"" or ""followed by"",
  ""confidence"": 0.0 to 1.0,
  ""reasoning"": ""brief explanation""
}}}}

Examples:
Input: ""open chrome and maximize it""
Output: {{{{""is_compound"": true, ""segments"": [""open chrome"", ""maximize it""], ""coordination_type"": ""and"", ""confidence"": 0.95, ""reasoning"": ""Two distinct actions: launch app and window operation""}}}}

Input: ""play some music""
Output: {{{{""is_compound"": false, ""segments"": [], ""coordination_type"": """", ""confidence"": 0.98, ""reasoning"": ""Single action request""}}}}

Input: ""open notepad then save the file""
Output: {{{{""is_compound"": true, ""segments"": [""open notepad"", ""save the file""], ""coordination_type"": ""then"", ""confidence"": 0.92, ""reasoning"": ""Sequential actions with temporal ordering""}}}}

Now analyze the input above and respond with JSON only.";
    }

    private AIDecompositionResult? ParseResponse(string aiResponse)
    {
        try
        {
            // Extract JSON from response (may have markdown code blocks)
            var json = ExtractJson(aiResponse);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Check if it's a compound command
            if (!root.TryGetProperty("is_compound", out var isCompoundProp) ||
                !isCompoundProp.GetBoolean())
            {
                return null;
            }

            // Parse segments
            if (!root.TryGetProperty("segments", out var segmentsProp) ||
                segmentsProp.ValueKind != JsonValueKind.Array)
            {
                _logger.LogWarning("[AICompound] Missing or invalid 'segments' in response");
                return null;
            }

            var segments = segmentsProp.EnumerateArray()
                .Select(s => s.GetString())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToArray();

            // Validate segment count (2-5 per ADR-041)
            if (segments.Length < 2 || segments.Length > 5)
            {
                _logger.LogWarning("[AICompound] Invalid segment count: {Count} (expected 2-5)",
                    segments.Length);
                return null;
            }

            // Parse confidence
            if (!root.TryGetProperty("confidence", out var confidenceProp))
            {
                _logger.LogWarning("[AICompound] Missing 'confidence' in response");
                return null;
            }

            var confidence = confidenceProp.GetDouble();

            // Check confidence threshold
            if (confidence < MinConfidence)
            {
                _logger.LogDebug("[AICompound] Confidence {Confidence:F2} below threshold {Threshold}",
                    confidence, MinConfidence);
                return null;
            }

            // Parse coordination type
            var coordinationType = root.TryGetProperty("coordination_type", out var coordProp)
                ? coordProp.GetString() ?? "and"
                : "and";

            // Parse reasoning (optional)
            var reasoning = root.TryGetProperty("reasoning", out var reasoningProp)
                ? reasoningProp.GetString()
                : null;

            return new AIDecompositionResult
            {
                Segments = segments,
                CoordinationType = coordinationType,
                Confidence = confidence,
                Reasoning = reasoning
            };
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "[AICompound] Failed to parse JSON response: {Response}",
                aiResponse);
            return null;
        }
    }

    /// <summary>
    /// Extracts JSON from AI response, handling markdown code blocks.
    /// </summary>
    private static string ExtractJson(string response)
    {
        var trimmed = response.Trim();

        // Handle markdown code blocks: ```json\n{...}\n```
        if (trimmed.StartsWith("```"))
        {
            var lines = trimmed.Split('\n');
            var jsonLines = lines
                .Skip(1) // Skip opening ```json
                .TakeWhile(line => !line.Trim().StartsWith("```")) // Take until closing ```
                .ToArray();

            return string.Join("\n", jsonLines);
        }

        // Direct JSON response
        return trimmed;
    }
}

/// <summary>
/// Result of AI-powered compound command decomposition.
/// </summary>
public sealed record AIDecompositionResult
{
    /// <summary>
    /// Sequential command segments (2-5 items).
    /// </summary>
    public required string[] Segments { get; init; }

    /// <summary>
    /// Coordination keyword detected: "and", "then", "followed by", etc.
    /// </summary>
    public required string CoordinationType { get; init; }

    /// <summary>
    /// AI confidence score (0.0-1.0). Threshold is 0.85 for acceptance.
    /// </summary>
    public required double Confidence { get; init; }

    /// <summary>
    /// AI's explanation of the decomposition (for debugging/logging).
    /// </summary>
    public string? Reasoning { get; init; }
}
