using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Providers;

/// <summary>
/// Single-provider streaming adapter.
/// Each provider (Groq, Gemini, OpenRouter) implements this interface.
/// The gateway is the only caller — never used directly by other modules.
///
/// Contract:
///   - Must stream tokens as they arrive; never buffer the full response
///   - Must respect the CancellationToken and stop immediately on cancellation
///   - Must throw ProviderException on any non-retriable error so the circuit breaker
///     can record the failure
///   - NEVER logs or caches the raw API key — use the key only in the Authorization header
/// </summary>
public interface IProviderAdapter
{
    string ProviderId { get; }

    /// <summary>Privacy tier this provider is cleared for (cloud providers = Sensitive max).</summary>
    PrivacyTier MaxPrivacyTier { get; }

    /// <summary>Estimated cost per 1K tokens in USD. Used for cost-ceiling enforcement.</summary>
    decimal CostPer1KTokens { get; }

    IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        CancellationToken ct = default);

    /// <summary>Asks the provider whether it accepts this key, without generating anything.</summary>
    Task<ApiKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct = default) =>
        Task.FromResult(ApiKeyCheck.NotChecked);
}

public sealed record ProviderRequest
{
    internal string? ApiKey { get; init; }
    internal ProviderUsage? Usage { get; private set; }
    public void ReportUsage(ProviderUsage usage) => Usage = usage;

    public required string SystemPrompt   { get; init; }
    public required string UserMessage    { get; init; }
    public required string ModelId        { get; init; }
    public required int    MaxTokens      { get; init; }
    public required double Temperature    { get; init; }
    public JARVIS.Contracts.Interfaces.GenerationModality Modality { get; init; } = JARVIS.Contracts.Interfaces.GenerationModality.Conversational;
    
    /// <summary>
    /// Optional image data for multi-modal (vision) requests.
    /// Supported by vision-capable models (e.g., Gemini).
    /// </summary>
    public IReadOnlyList<JARVIS.Contracts.Interfaces.ImageContent>? Images { get; init; }
}

public sealed record ProviderUsage(int InputTokens, int OutputTokens, int? CachedInputTokens = null,
    int? ReasoningTokens = null, decimal? BilledUsd = null)
{
    internal static int? ReadCount(System.Text.Json.JsonElement parent, string property) =>
        parent.ValueKind == System.Text.Json.JsonValueKind.Object &&
        parent.TryGetProperty(property, out var result) && result.ValueKind == System.Text.Json.JsonValueKind.Number &&
        result.TryGetInt32(out var count) && count >= 0 ? count : null;

    internal static ProviderUsage? FromChat(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || ReadCount(usage, "prompt_tokens") is not { } input ||
            ReadCount(usage, "completion_tokens") is not { } output) return null;
        usage.TryGetProperty("prompt_tokens_details", out var promptDetails);
        usage.TryGetProperty("completion_tokens_details", out var outputDetails);
        decimal? cost = usage.TryGetProperty("cost", out var billed) &&
            billed.ValueKind == System.Text.Json.JsonValueKind.Number && billed.TryGetDecimal(out var dollars) &&
            dollars >= 0 ? dollars : null;
        return new(input, output, ReadCount(promptDetails, "cached_tokens"), ReadCount(outputDetails, "reasoning_tokens"), cost);
    }
}

public sealed class ProviderException : Exception
{
    public ProviderErrorKind Kind { get; }
    public bool IsRetriable       { get; }
    /// <summary>Server-requested wait before retrying (HTTP 429 Retry-After), when known.</summary>
    public TimeSpan? RetryAfter   { get; init; }

    public ProviderException(string message, ProviderErrorKind kind, bool retriable = false)
        : base(message)
    {
        Kind        = kind;
        IsRetriable = retriable;
    }
}

public enum ProviderErrorKind
{
    AuthFailure,
    RateLimited,
    ContentPolicyRejected,
    Timeout,
    NetworkError,
    InvalidResponse,
    Unknown,
    QuotaExceeded,
    ModelUnavailable,
    RequestRejected,
    ServiceUnavailable
}
