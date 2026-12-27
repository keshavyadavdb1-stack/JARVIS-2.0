using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway.Vision;

/// <summary>
/// Ollama LLaVA vision service for complete image understanding.
/// Runs locally via Ollama - completely offline, unlimited usage.
/// </summary>
public interface IOllamaVision
{
    Task<string> AnalyzeImageAsync(string imagePath, string query, CancellationToken ct = default);
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
}

public sealed class OllamaVisionService : IOllamaVision
{
    private readonly HttpClient _http;
    private readonly string _endpoint;
    private readonly string _model;
    private readonly ILogger<OllamaVisionService> _logger;

    public OllamaVisionService(
        HttpClient httpClient,
        string endpoint,
        string model,
        ILogger<OllamaVisionService> logger)
    {
        _http = httpClient;
        _endpoint = endpoint.TrimEnd('/');
        _model = model;
        _logger = logger;

        _logger.LogInformation("OllamaVision initialized: endpoint={Endpoint}, model={Model}", 
            _endpoint, _model);
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await _http.GetAsync($"{_endpoint}/api/tags", ct);
            if (!response.IsSuccessStatusCode)
                return false;

            var content = await response.Content.ReadAsStringAsync(ct);
            var tags = JsonSerializer.Deserialize<OllamaModelsResponse>(content);
            
            // Check if our model is available
            var modelAvailable = tags?.Models?.Any(m => 
                m.Name.StartsWith(_model, StringComparison.OrdinalIgnoreCase)) ?? false;

            _logger.LogDebug("Ollama availability check: {Available}, model={Model}", 
                modelAvailable, _model);

            return modelAvailable;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ollama availability check failed");
            return false;
        }
    }

    public async Task<string> AnalyzeImageAsync(
        string imagePath, 
        string query, 
        CancellationToken ct = default)
    {
        try
        {
            // Load and encode image
            if (!File.Exists(imagePath))
            {
                throw new FileNotFoundException($"Image not found: {imagePath}");
            }

            var imageBytes = await File.ReadAllBytesAsync(imagePath, ct);
            var base64Image = Convert.ToBase64String(imageBytes);

            _logger.LogDebug("Sending image to Ollama: size={Size}KB, query={Query}", 
                imageBytes.Length / 1024, query);

            // Build Ollama API request
            var request = new OllamaGenerateRequest
            {
                Model = _model,
                Prompt = query,
                Images = new[] { base64Image },
                Stream = false,
                Options = new OllamaOptions
                {
                    Temperature = 0.7f,
                    NumPredict = 500 // Max tokens for response
                }
            };

            var json = JsonSerializer.Serialize(request, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });

            var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var response = await _http.PostAsync($"{_endpoint}/api/generate", content, ct);

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(
                    $"Ollama request failed: {response.StatusCode} - {error}");
            }

            var resultJson = await response.Content.ReadAsStringAsync(ct);
            var result = JsonSerializer.Deserialize<OllamaGenerateResponse>(resultJson, 
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

            if (result == null || string.IsNullOrWhiteSpace(result.Response))
            {
                throw new InvalidOperationException("Ollama returned empty response");
            }

            _logger.LogInformation("Ollama analysis complete: {Length} chars", 
                result.Response.Length);

            return result.Response;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ollama vision analysis failed");
            throw;
        }
    }
}

// ── Ollama API DTOs ────────────────────────────────────────────────────────

internal sealed record OllamaGenerateRequest
{
    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("prompt")]
    public required string Prompt { get; init; }

    [JsonPropertyName("images")]
    public string[]? Images { get; init; }

    [JsonPropertyName("stream")]
    public bool Stream { get; init; }

    [JsonPropertyName("options")]
    public OllamaOptions? Options { get; init; }
}

internal sealed record OllamaOptions
{
    [JsonPropertyName("temperature")]
    public float Temperature { get; init; }

    [JsonPropertyName("num_predict")]
    public int NumPredict { get; init; }
}

internal sealed record OllamaGenerateResponse
{
    [JsonPropertyName("model")]
    public string? Model { get; init; }

    [JsonPropertyName("response")]
    public string? Response { get; init; }

    [JsonPropertyName("done")]
    public bool Done { get; init; }

    [JsonPropertyName("context")]
    public int[]? Context { get; init; }

    [JsonPropertyName("total_duration")]
    public long TotalDuration { get; init; }

    [JsonPropertyName("load_duration")]
    public long LoadDuration { get; init; }

    [JsonPropertyName("prompt_eval_duration")]
    public long PromptEvalDuration { get; init; }

    [JsonPropertyName("eval_duration")]
    public long EvalDuration { get; init; }
}

internal sealed record OllamaModelsResponse
{
    [JsonPropertyName("models")]
    public List<OllamaModel>? Models { get; init; }
}

internal sealed record OllamaModel
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("modified_at")]
    public DateTime ModifiedAt { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }
}
