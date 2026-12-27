using System.Text.Json.Serialization;

namespace JARVIS.BrowserBridge.Protocol;

/// <summary>
/// PHASE 3: Response from browser extension to JARVIS.
/// Matches command by ID for async correlation.
/// </summary>
public sealed record BrowserResponse
{
    /// <summary>Echo of the command nonce, required for replay protection.</summary>
    [JsonPropertyName("nonce")]
    public string? Nonce { get; init; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("id")]
    public required string Id { get; init; } // Matches BrowserCommand.Id

    [JsonPropertyName("success")]
    public required bool Success { get; init; }

    [JsonPropertyName("result")]
    public object? Result { get; init; } // Command-specific result data

    [JsonPropertyName("error")]
    public string? Error { get; init; } // Error message if success=false

    [JsonPropertyName("errorCode")]
    public string? ErrorCode { get; init; }

    [JsonPropertyName("executionTimeMs")]
    public int ExecutionTimeMs { get; init; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, object>? Metadata { get; init; } // Optional metadata (URL, title, etc.)
}

/// <summary>
/// Browser session info sent on connection.
/// </summary>
public sealed record BrowserConnectionInfo
{
    [JsonPropertyName("browserName")]
    public required string BrowserName { get; init; } // "Chrome", "Edge", "Firefox"

    [JsonPropertyName("browserVersion")]
    public required string BrowserVersion { get; init; }

    [JsonPropertyName("extensionVersion")]
    public required string ExtensionVersion { get; init; }

    [JsonPropertyName("currentUrl")]
    public string? CurrentUrl { get; init; }

    [JsonPropertyName("currentTitle")]
    public string? CurrentTitle { get; init; }

    [JsonPropertyName("sessionId")]
    public required string SessionId { get; init; }
}

/// <summary>
/// Navigation result with page information.
/// </summary>
public sealed record NavigationResult
{
    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("loadTimeMs")]
    public int LoadTimeMs { get; init; }

    [JsonPropertyName("statusCode")]
    public int? StatusCode { get; init; }
}

/// <summary>
/// Extracted data from page.
/// </summary>
public sealed record ExtractionResult
{
    [JsonPropertyName("data")]
    public required Dictionary<string, object> Data { get; init; } // key → extracted value(s)

    [JsonPropertyName("extractedAt")]
    public DateTimeOffset ExtractedAt { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }
}

/// <summary>
/// Screenshot data.
/// </summary>
public sealed record ScreenshotResult
{
    [JsonPropertyName("dataUrl")]
    public required string DataUrl { get; init; } // data:image/png;base64,...

    [JsonPropertyName("width")]
    public int Width { get; init; }

    [JsonPropertyName("height")]
    public int Height { get; init; }

    [JsonPropertyName("format")]
    public string Format { get; init; } = "png";
}

/// <summary>
/// Script execution result.
/// </summary>
public sealed record ScriptResult
{
    [JsonPropertyName("returnValue")]
    public object? ReturnValue { get; init; }

    [JsonPropertyName("logs")]
    public List<string>? Logs { get; init; } // Console logs during execution
}
