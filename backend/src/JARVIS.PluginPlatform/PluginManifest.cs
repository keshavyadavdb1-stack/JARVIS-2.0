using System.Text.Json;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Deserializable record representing the manifest JSON embedded in PluginPackage.ManifestJson.
/// Schema validation enforced by PluginManifestValidator.
/// </summary>
public sealed record PluginManifest
{
    public string? Id { get; init; }  // Alias for PluginId for test compatibility
    public string? PluginId { get; init; }
    public string? EffectivePluginId => !string.IsNullOrEmpty(PluginId) ? PluginId : Id;
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? Description { get; init; }
    public string? Author { get; init; }
    public string? EntryAssembly { get; init; }
    public string? TrustTier { get; init; }
    public string? MinJarvisVersion { get; init; }
    public string[]? Capabilities { get; init; } = Array.Empty<string>();
    public string[]? Permissions { get; init; } = Array.Empty<string>();
    public string[]? Dependencies { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Parse manifest JSON into PluginManifest record.
    /// </summary>
    public static PluginManifest? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<PluginManifest>(json, new JsonSerializerOptions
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
    /// Try to parse manifest JSON. Returns true if parsing succeeded, false otherwise.
    /// </summary>
    public static bool TryParse(string json, out PluginManifest? manifest, out string? error)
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
            manifest = JsonSerializer.Deserialize<PluginManifest>(json, new JsonSerializerOptions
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
}
