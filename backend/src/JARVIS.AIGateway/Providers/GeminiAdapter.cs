using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Providers;

/// <summary>Google Gemini streaming adapter for JSON-array responses.</summary>
public sealed class GeminiAdapter : IProviderAdapter
{
    private readonly HttpClient _http;
    private const string BaseUrl =
        "https://generativelanguage.googleapis.com/v1beta/models/{0}:streamGenerateContent";

    public string ProviderId          => "gemini";
    public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
    public decimal CostPer1KTokens    => 0.000075m; // gemini-1.5-flash

    public GeminiAdapter(HttpClient http) => _http = http;

    /// <summary>Lists the models: needs the key, generates nothing.</summary>
    public Task<ApiKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct = default) =>
        ProviderErrors.CheckKeyAsync(_http, new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1")
        {
            Headers = { { "x-goog-api-key", apiKey } }
        }, ct);

    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var url = string.Format(BaseUrl, Uri.EscapeDataString(request.ModelId));

        // Build parts array: text first, then images if present
        var parts = new List<object>
        {
            new { text = $"{request.SystemPrompt}\n\n{request.UserMessage}" }
        };

        // Add image parts for vision requests
        if (request.Images != null && request.Images.Count > 0)
        {
            foreach (var img in request.Images)
            {
                parts.Add(new
                {
                    inline_data = new
                    {
                        mime_type = img.MimeType,
                        data = img.DataBase64
                    }
                });
            }
        }

        var payload = JsonSerializer.Serialize(new
        {
            contents = new[]
            {
                new
                {
                    role  = "user",
                    parts = parts.ToArray()
                }
            },
            generationConfig = new
            {
                maxOutputTokens = request.MaxTokens,
                temperature     = request.Temperature
            }
        });

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrEmpty(request.ApiKey))
            httpRequest.Headers.Add("x-goog-api-key", request.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest,
                HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            throw new ProviderException("Gemini HTTP request failed.",
                ProviderErrorKind.NetworkError, retriable: true);
        }

        using var ownedResponse = response;
        if (!response.IsSuccessStatusCode)
            throw await ProviderErrors.FromResponseAsync("Gemini", response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var complete = false;
        await foreach (var frame in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: ct))
        {
            if (frame.TryGetProperty("usageMetadata", out var usage) &&
                ProviderUsage.ReadCount(usage, "promptTokenCount") is { } input &&
                ProviderUsage.ReadCount(usage, "totalTokenCount") is { } total && total >= input)
                request.ReportUsage(new(input, total - input,
                    ProviderUsage.ReadCount(usage, "cachedContentTokenCount"),
                    ProviderUsage.ReadCount(usage, "thoughtsTokenCount")));

            if (frame.TryGetProperty("error", out _))
                throw new ProviderException("Gemini reported a stream error.", ProviderErrorKind.InvalidResponse);
            if (!frame.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0) continue;
            var candidate = candidates[0];
            if (candidate.TryGetProperty("finishReason", out var finish))
            {
                if (finish.GetString() != "STOP")
                    throw new ProviderException("Gemini ended generation without a complete response.",
                        ProviderErrorKind.InvalidResponse);
                complete = true;
            }
            if (!candidate.TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var partsOut)) continue;
            foreach (var part in partsOut.EnumerateArray())
            {
                if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
                if (part.TryGetProperty("text", out var text) && text.GetString() is { Length: > 0 } token)
                    yield return token;
            }
        }

        if (!complete)
            throw new ProviderException("Gemini stream ended before completion.", ProviderErrorKind.InvalidResponse);
    }
}
