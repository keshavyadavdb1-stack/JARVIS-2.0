using System.Text.Json;
using System.Text.Json.Serialization;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Version 2 plugin manifest for marketplace discovery and installation.
/// Extends V1 manifest with marketplace metadata.
/// Backward compatible - V1 manifests are still supported.
/// </summary>
public sealed record PluginManifestV2
{
    [JsonPropertyName("pluginId")]
    public string PluginId { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; init; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; init; } = string.Empty;

    [JsonPropertyName("iconUrl")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("homepageUrl")]
    public string? HomepageUrl { get; init; }

    [JsonPropertyName("tags")]
    public string[] Tags { get; init; } = Array.Empty<string>();

    [JsonPropertyName("dllFileName")]
    public string DllFileName { get; init; } = string.Empty;

    [JsonPropertyName("dependencies")]
    public string[] Dependencies { get; init; } = Array.Empty<string>();

    [JsonPropertyName("permissions")]
    public string[] Permissions { get; init; } = Array.Empty<string>();

    [JsonPropertyName("trustTier")]
    public string? TrustTier { get; init; }

    [JsonPropertyName("capabilities")]
    public string[]? Capabilities { get; init; }

    /// <summary>
    /// Parse V2 manifest JSON into PluginManifestV2 record.
    /// </summary>
    public static PluginManifestV2? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<PluginManifestV2>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Try to parse V2 manifest JSON. Returns true if parsing succeeded, false otherwise.
    /// </summary>
    public static bool TryParse(string json, out PluginManifestV2? manifest, out string? error)
    {
        manifest = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Manifest JSON is empty.";
            return false;
        }

        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifestV2>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            
            if (manifest is null)
            {
                error = "Failed to deserialize manifest JSON.";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Serialize to JSON string.
    /// </summary>
    public string ToJson()
    {
        return JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }
}
