using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Providers;

/// <summary>
/// OpenRouter provider — OpenAI-compatible API (non-streaming for reliability).
/// Endpoint: https://openrouter.ai/api/v1/chat/completions
/// </summary>
public sealed class OpenRouterAdapter : IProviderAdapter
{
    private readonly HttpClient _http;
    private const string BaseUrl = "https://openrouter.ai/api/v1/chat/completions";

    public string ProviderId          => "openrouter";
    public PrivacyTier MaxPrivacyTier => PrivacyTier.Sensitive;
    public decimal CostPer1KTokens    => 0.00015m;

    public OpenRouterAdapter(HttpClient http) => _http = http;

    /// <summary>Reads the key's own record. The model list is public there, so it would accept any key.</summary>
    public Task<ApiKeyCheck> CheckKeyAsync(string apiKey, CancellationToken ct = default) =>
        ProviderErrors.CheckKeyAsync(_http, new HttpRequestMessage(HttpMethod.Get, "https://openrouter.ai/api/v1/key")
        {
            Headers = { Authorization = new("Bearer", apiKey) }
        }, ct);

    public async IAsyncEnumerable<string> StreamAsync(
        ProviderRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            model       = request.ModelId,
            messages    = new[]
            {
                new { role = "system", content = request.SystemPrompt },
                new { role = "user",   content = request.UserMessage  }
            },
            max_tokens  = request.MaxTokens,
            temperature = request.Temperature,
            stream      = false
        });

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BaseUrl)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(request.ApiKey))
            httpRequest.Headers.Authorization = new("Bearer", request.ApiKey);
        httpRequest.Headers.Add("HTTP-Referer", "jarvis://desktop");
        httpRequest.Headers.Add("X-Title", "JARVIS Desktop Assistant");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, ct);
        }
        catch (HttpRequestException)
        {
            throw new ProviderException("OpenRouter HTTP request failed.",
                ProviderErrorKind.NetworkError, retriable: true);
        }

        using var ownedResponse = response;
        if (!response.IsSuccessStatusCode)
            throw await ProviderErrors.FromResponseAsync("OpenRouter", response, ct);

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        string fullContent;
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            var choice = doc.RootElement.GetProperty("choices")[0];
            if (ProviderUsage.FromChat(doc.RootElement) is { } usage) request.ReportUsage(usage);
            if (!choice.TryGetProperty("finish_reason", out var finish) || finish.GetString() != "stop")
                throw new JsonException("OpenRouter generation did not complete.");
            fullContent = choice
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? string.Empty;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new ProviderException("OpenRouter response was incomplete or invalid.",
                ProviderErrorKind.InvalidResponse);
        }

        if (!string.IsNullOrWhiteSpace(fullContent))
            yield return fullContent;
    }
}
