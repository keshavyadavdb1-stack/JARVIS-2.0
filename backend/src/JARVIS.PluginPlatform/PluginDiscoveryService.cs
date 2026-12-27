using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Plugin Discovery Service - Phase 6.1
/// Scans plugin directories, validates manifests, and builds a registry of available plugins.
/// ADR-016: Version 1 supports BuiltInTrusted and SignedFirstParty only.
/// </summary>
public sealed class PluginDiscoveryService
{
    private readonly ILogger<PluginDiscoveryService> _logger;
    private readonly string _pluginRootPath;

    public PluginDiscoveryService(ILogger<PluginDiscoveryService> logger)
        : this(Path.Combine(AppContext.BaseDirectory, "plugins"), logger)
    {
    }

    public PluginDiscoveryService(
        string pluginRootPath,
        ILogger<PluginDiscoveryService> logger)
    {
        _pluginRootPath = pluginRootPath ?? throw new ArgumentNullException(nameof(pluginRootPath));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Discover all plugins in the plugin root directory.
    /// Returns a list of discovered plugin packages with their metadata.
    /// </summary>
    public async Task<PluginDiscoveryResult> DiscoverPluginsAsync(CancellationToken ct = default)
    {
        return await DiscoverPluginsAsync(_pluginRootPath, ct);
    }

    /// <summary>
    /// Discover all plugins in a specific directory (for tests).
    /// </summary>
    public async Task<PluginDiscoveryResult> DiscoverPluginsAsync(string pluginDirectory, CancellationToken ct = default)
    {
        var result = new PluginDiscoveryResult();

        if (!Directory.Exists(pluginDirectory))
        {
            _logger.LogWarning("Plugin directory not found: {Path}", pluginDirectory);
            return result;
        }

        _logger.LogInformation("Discovering plugins in: {Path}", pluginDirectory);

        try
        {
            // Scan for plugin directories (each plugin should be in its own subdirectory)
            var pluginDirectories = Directory.GetDirectories(pluginDirectory);
            _logger.LogDebug("Found {Count} plugin directories", pluginDirectories.Length);
            var seenPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pluginDir in pluginDirectories)
            {
                if (ct.IsCancellationRequested)
                    break;

                var pluginName = Path.GetFileName(pluginDir);
                _logger.LogDebug("Scanning plugin directory: {PluginName}", pluginName);

                var discoveryItem = await DiscoverPluginAsync(pluginDir, pluginName, ct);
                
                if (discoveryItem.IsValid)
                {
                    var pid = discoveryItem.Package!.PluginId;
                    if (seenPluginIds.Contains(pid))
                    {
                        discoveryItem.IsValid = false;
                        discoveryItem.ValidationError = $"Duplicate plugin ID: '{pid}' was already discovered";
                        result.InvalidPlugins.Add(discoveryItem);
                        _logger.LogWarning("Duplicate plugin in {Directory}: {PluginId}", pluginName, pid);
                    }
                    else
                    {
                        seenPluginIds.Add(pid);
                        result.ValidPlugins.Add(discoveryItem);
                        _logger.LogInformation("Discovered valid plugin: {PluginId} v{Version}",
                            pid, discoveryItem.Manifest!.Version);
                    }
                }
                else
                {
                    result.InvalidPlugins.Add(discoveryItem);
                    _logger.LogWarning("Invalid plugin in {Directory}: {Reason}",
                        pluginName, discoveryItem.ValidationError);
                }
            }

            _logger.LogInformation("Plugin discovery complete: {Valid} valid, {Invalid} invalid",
                result.ValidPlugins.Count, result.InvalidPlugins.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Plugin discovery failed");
            result.DiscoveryError = ex.Message;
        }

        return result;
    }

    /// <summary>
    /// Discover a single plugin from a directory.
    /// </summary>
    private async Task<PluginDiscoveryItem> DiscoverPluginAsync(
        string pluginDirectory,
        string pluginName,
        CancellationToken ct)
    {
        var item = new PluginDiscoveryItem
        {
            PluginDirectory = pluginDirectory,
            PluginName = pluginName
        };

        try
        {
            // 1. Look for manifest.json or plugin.json
            var manifestPath = Path.Combine(pluginDirectory, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                manifestPath = Path.Combine(pluginDirectory, "plugin.json");
            }

            if (!File.Exists(manifestPath))
            {
                item.ValidationError = "manifest.json or plugin.json not found";
                return item;
            }

            // 2. Read and parse manifest
            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct);
            if (!PluginManifest.TryParse(manifestJson, out var manifest, out var parseError))
            {
                item.ValidationError = $"Manifest parse error: {parseError}";
                return item;
            }

            item.Manifest = manifest;

            // 3. Validate manifest using static validator
            var validation = PluginManifestValidator.Validate(manifest!);
            if (!validation.IsValid)
            {
                item.ValidationError = string.Join("; ", validation.Errors);
                return item;
            }

            // 4. Verify manifest PluginId matches directory name convention
            var effectiveId = manifest!.EffectivePluginId;
            if (!string.Equals(effectiveId, pluginName, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Plugin directory name '{Dir}' doesn't match PluginId '{Id}', using PluginId",
                    pluginName, effectiveId);
            }

            // 5. Parse trust tier
            if (!Enum.TryParse<PluginTrustTier>(manifest.TrustTier, out var trustTier))
            {
                item.ValidationError = $"Invalid trust tier: {manifest.TrustTier}";
                return item;
            }

            // 6. Reject dormant tiers (Version 1: BuiltInTrusted and SignedFirstParty only)
            if (!PluginLifecycleService.ActiveV1Tiers.Contains(trustTier))
            {
                item.ValidationError = $"Trust tier '{trustTier}' is dormant in Version 1 (ADR-016)";
                return item;
            }

            // 7. Look for plugin DLL (optional during initial discovery, required at load time)
            var dllName = manifest.EntryAssembly ?? $"{effectiveId}.dll";
            var dllPath = Path.Combine(pluginDirectory, dllName);
            if (!File.Exists(dllPath))
            {
                dllPath = Path.Combine(pluginDirectory, $"{effectiveId}.dll");
                if (!File.Exists(dllPath))
                {
                    // Try alternate naming convention
                    var altPath = Path.Combine(pluginDirectory, "plugin.dll");
                    if (File.Exists(altPath))
                    {
                        dllPath = altPath;
                    }
                }
            }

            item.AssemblyPath = dllPath;

            // 8. Look for optional signature file
            var signaturePath = Path.Combine(pluginDirectory, "signature.json");
            if (File.Exists(signaturePath))
            {
                var signatureJson = await File.ReadAllTextAsync(signaturePath, ct);
                item.SignatureJson = signatureJson;
            }

            // 9. Build plugin package
            item.Package = new PluginPackage
            {
                PluginId = effectiveId!,
                Version = manifest.Version ?? "1.0.0",
                ManifestJson = manifestJson,
                DeclaredTrustTier = trustTier,
                AuthenticodeSignature = item.SignatureJson ?? string.Empty,
                BinaryPath = dllPath
            };

            item.IsValid = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error discovering plugin in {Directory}", pluginDirectory);
            item.ValidationError = $"Discovery error: {ex.Message}";
        }

        return item;
    }

    /// <summary>
    /// Get dependency graph for plugins to determine load order.
    /// Currently returns a simple list; future enhancement would analyze dependencies.
    /// </summary>
    public List<PluginDiscoveryItem> GetLoadOrder(List<PluginDiscoveryItem> plugins)
    {
        // Phase 6.1: Simple approach - no dependency resolution yet
        // Future: Parse manifest dependencies and build a topological sort
        
        // For now: BuiltInTrusted first, then SignedFirstParty
        return plugins
            .OrderBy(p => p.Package!.DeclaredTrustTier == PluginTrustTier.BuiltInTrusted ? 0 : 1)
            .ThenBy(p => p.Package!.PluginId)
            .ToList();
    }

    /// <summary>
    /// Validate a plugin manifest (public API for tests).
    /// </summary>
    public (bool isValid, string? error) ValidateManifest(PluginManifest manifest)
    {
        if (manifest == null)
        {
            return (false, "Manifest is null");
        }

        var validation = PluginManifestValidator.Validate(manifest);
        if (!validation.IsValid)
        {
            return (false, string.Join("; ", validation.Errors));
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            return (false, "Name is required.");
        }

        return (true, null);
    }
}

/// <summary>
/// Result of plugin discovery operation.
/// </summary>
public sealed class PluginDiscoveryResult
{
    public List<PluginDiscoveryItem> ValidPlugins { get; } = new();
    public List<PluginDiscoveryItem> InvalidPlugins { get; } = new();
    public string? DiscoveryError { get; set; }

    public bool HasError => !string.IsNullOrEmpty(DiscoveryError);
    public int TotalDiscovered => ValidPlugins.Count + InvalidPlugins.Count;
}

/// <summary>
/// Discovered plugin with metadata and validation status.
/// </summary>
public sealed class PluginDiscoveryItem
{
    public string PluginDirectory { get; set; } = string.Empty;
    public string PluginName { get; set; } = string.Empty;
    public string? AssemblyPath { get; set; }
    public string? SignatureJson { get; set; }
    public PluginManifest? Manifest { get; set; }
    public PluginPackage? Package { get; set; }
    public bool IsValid { get; set; }
    public string? ValidationError { get; set; }
    public DateTime DiscoveredAt { get; set; } = DateTime.UtcNow;
}
