using System.Text.Json.Serialization;

namespace JARVIS.BrowserBridge.Protocol;

/// <summary>
/// PHASE 3: Browser command sent from JARVIS to browser extension.
/// Uses JSON-RPC 2.0 style protocol for WebSocket communication.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "method")]
[JsonDerivedType(typeof(NavigateCommand), "navigate")]
[JsonDerivedType(typeof(ClickCommand), "click")]
[JsonDerivedType(typeof(FillFormCommand), "fillForm")]
[JsonDerivedType(typeof(SubmitFormCommand), "submitForm")]
[JsonDerivedType(typeof(ReadPageCommand), "readPage")]
[JsonDerivedType(typeof(ExtractDataCommand), "extractData")]
[JsonDerivedType(typeof(ScreenshotCommand), "screenshot")]
public abstract record BrowserCommand
{
    [JsonPropertyName("id")]
    public required string Id { get; init; } // Unique command ID for matching responses

    [JsonIgnore]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("timeout")]
    public int TimeoutMs { get; init; } = 30000; // Default 30 second timeout

    /// <summary>
    /// Per-command nonce. The response must echo it; a stale or replayed frame cannot satisfy a
    /// live command because its nonce no longer matches.
    /// </summary>
    [JsonPropertyName("nonce")]
    public string Nonce { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>When the command was issued. Lets either side reject stale frames.</summary>
    [JsonPropertyName("issuedAt")]
    public DateTimeOffset IssuedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Navigate to a URL.
/// </summary>
public sealed record NavigateCommand : BrowserCommand
{
    [JsonPropertyName("url")]
    public required string Url { get; init; }

    [JsonPropertyName("waitUntil")]
    public string WaitUntil { get; init; } = "load"; // "load", "domcontentloaded", "networkidle"
}

/// <summary>
/// Click an element matching a CSS selector.
/// </summary>
public sealed record ClickCommand : BrowserCommand
{
    [JsonPropertyName("selector")]
    public required string Selector { get; init; }

    [JsonPropertyName("waitForSelector")]
    public bool WaitForSelector { get; init; } = true;

    [JsonPropertyName("button")]
    public string Button { get; init; } = "left"; // "left", "middle", "right"
}

/// <summary>
/// Fill a form with values.
/// </summary>
public sealed record FillFormCommand : BrowserCommand
{
    [JsonPropertyName("fields")]
    public required Dictionary<string, string> Fields { get; init; } // selector → value

    [JsonPropertyName("expectedUrl")]
    public required string ExpectedUrl { get; init; }
}

/// <summary>
/// Submit the form that holds already filled fields, through its own submit button.
/// </summary>
public sealed record SubmitFormCommand : BrowserCommand
{
    [JsonPropertyName("fields")]
    public required Dictionary<string, string> Fields { get; init; }

    [JsonPropertyName("expectedUrl")]
    public required string ExpectedUrl { get; init; }

    /// <summary>When set, the form must send its data to exactly this address.</summary>
    [JsonPropertyName("expectedAction")]
    public string? ExpectedAction { get; init; }
}

/// <summary>
/// Read the text shown on one exact page.
/// </summary>
public sealed record ReadPageCommand : BrowserCommand
{
    [JsonPropertyName("expectedUrl")]
    public required string ExpectedUrl { get; init; }

    [JsonPropertyName("maxChars")]
    public required int MaxChars { get; init; }
}

/// <summary>
/// Extract data from the page using CSS selectors.
/// </summary>
public sealed record ExtractDataCommand : BrowserCommand
{
    [JsonPropertyName("selectors")]
    public required Dictionary<string, string> Selectors { get; init; } // key → selector

    [JsonPropertyName("extractAs")]
    public string ExtractAs { get; init; } = "text"; // "text", "html", "attribute"

    [JsonPropertyName("attribute")]
    public string? Attribute { get; init; } // For extractAs="attribute"

    [JsonPropertyName("multiple")]
    public bool Multiple { get; init; } // Extract all matching elements or just first
}

/// <summary>
/// Capture a screenshot of the current page or element.
/// </summary>
public sealed record ScreenshotCommand : BrowserCommand
{
    [JsonPropertyName("selector")]
    public string? Selector { get; init; } // Null = full page, otherwise element screenshot

    [JsonPropertyName("format")]
    public string Format { get; init; } = "png"; // "png", "jpeg"

    [JsonPropertyName("quality")]
    public int Quality { get; init; } = 90; // JPEG quality 0-100
}
