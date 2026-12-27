using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Providers;

/// <summary>
/// Groq provider — OpenAI-compatible streaming API.
/// Endpoint: https://api.groq.com/openai/v1/chat/completions
/// Model is configured via appsettings.json (AI:GroqModel) with AIGatewayConfig as
/// the struct default. The previously documented llama-3.3-70b-versatile was retired
/// (Aug 2026) and replaced with openai/gpt-oss-120b. Do not hardcode a model here;
/// always read from AIGatewayConfig.GroqModel.
///
/// ADR-022: provider never receives memory content classified PrivacyCritical or CloudExcluded.
/// That filtering is enforced by ContextService before any request reaches here.
/// </summary>
public sealed class GroqAdapter : IProviderAdapter
{
    private readonly HttpClient _http;
    private const string BaseUrl = "https://api.groq.com/openai/v1/chat/completions";

    public string ProviderId      => "groq";
    public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
    public decimal CostPer1KTokens    => 0.00059m;

    public GroqAdapter(HttpClient http) => _http = http;

    /// <summary>Lists the models: needs the key, generates nothing.</summary>
    public Task<ApiKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct = default) =>
        ProviderErrors.CheckKeyAsync(_http, new HttpRequestMessage(HttpMethod.Get, "https://api.groq.com/openai/v1/models")
        {
            Headers = { Authorization = new("Bearer", apiKey) }
        }, ct);

    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Determine if JSON mode should be enforced based on modality
        var enforceJson = request.Modality == GenerationModality.StructuredPlan;

        var payloadObj = new Dictionary<string, object>
        {
            ["model"]       = request.ModelId,
            ["messages"]    = new[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user",   content = request.UserMessage  }
            },
            ["max_tokens"]  = request.MaxTokens,
            ["temperature"] = request.Temperature,
            ["stream"]      = true   // Enable streaming for better responsiveness (ADR-031)
        };

        // gpt-oss models reason before answering and the reasoning counts against max_tokens:
        // at default effort a short budget (intent classification) can end with no answer at all.
        if (request.ModelId.StartsWith("openai/gpt-oss", StringComparison.OrdinalIgnoreCase))
            payloadObj["reasoning_effort"] = "low";

        // Enforce JSON mode for structured outputs
        if (enforceJson)
            payloadObj["response_format"] = new { type = "json_object" };

        var payload = JsonSerializer.Serialize(payloadObj);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BaseUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(request.ApiKey))
            httpRequest.Headers.Authorization = new("Bearer", request.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest,
                HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            throw new ProviderException("Groq HTTP request failed.",
                ProviderErrorKind.NetworkError, retriable: true);
        }

        using var ownedResponse = response;
        if (!response.IsSuccessStatusCode)
            throw await ProviderErrors.FromResponseAsync("Groq", response, ct);

        // Stream SSE lines asynchronously — never touch EndOfStream (CA2024).
        // ReadLineAsync returns null only when the stream is truly exhausted.
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new System.IO.StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                throw new ProviderException("Groq stream ended before its completion marker.",
                    ProviderErrorKind.InvalidResponse);
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!line.StartsWith("data: ")) continue;
            if (line == "data: [DONE]") break;

            var jsonData = line.Substring(6); // Remove "data: " prefix

            using var doc = JsonDocument.Parse(jsonData);

            var usage = ProviderUsage.FromChat(doc.RootElement);
            if (usage is null && doc.RootElement.TryGetProperty("x_groq", out var meta) &&
                meta.ValueKind == JsonValueKind.Object) usage = ProviderUsage.FromChat(meta);
            if (usage is not null) request.ReportUsage(usage);

            // Errors can arrive inside a 200 stream; surface them instead of ending silently.
            if (doc.RootElement.TryGetProperty("error", out var streamError))
            {
                var msg = streamError.TryGetProperty("message", out var m) ? m.GetString() : streamError.ToString();
                var rateLimited = (msg ?? "").Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                throw new ProviderException("Groq reported a stream error.",
                    rateLimited ? ProviderErrorKind.RateLimited : ProviderErrorKind.InvalidResponse,
                    retriable: true)
                {
                    RetryAfter = rateLimited ? ProviderRetry.ParseRetryAfter(response, msg) : null
                };
            }

            if (doc.RootElement.TryGetProperty("choices", out var choices) &&
                choices.GetArrayLength() > 0)
            {
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var finish) &&
                    finish.ValueKind == JsonValueKind.String && finish.GetString() != "stop")
                    throw new ProviderException("Groq ended generation without a complete response.",
                        ProviderErrorKind.InvalidResponse, retriable: false);
                if (!choice.TryGetProperty("delta", out var delta)) continue;
                if (delta.TryGetProperty("content", out var content))
                {
                    var token = content.GetString();
                    if (!string.IsNullOrEmpty(token))
                        yield return token;
                }
            }
        }
    }
}
