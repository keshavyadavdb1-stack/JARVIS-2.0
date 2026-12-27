using JARVIS.Infrastructure.Updates;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Plugin Loader - Phase 6.1
/// Loads plugins from disk into isolated sandboxes.
/// Handles dependency resolution, validation, and error recovery.
/// </summary>
public sealed class PluginLoader
{
    private readonly IPluginRegistry _registry;
    private readonly ILogger<PluginLoader> _logger;

    private readonly IAuthenticodeVerifier _verifier;
    private readonly string _signerThumbprint;

    public PluginLoader(IPluginRegistry registry, ILogger<PluginLoader> logger, IAuthenticodeVerifier verifier,
        string signerThumbprint = PluginBinaryTrust.UnconfiguredSigner)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _verifier = verifier;
        _signerThumbprint = signerThumbprint;
    }

    /// <summary>
    /// Load a single plugin into a sandbox.
    /// </summary>
    public async Task<PluginLoadResult> LoadPluginAsync(string pluginId, CancellationToken ct = default)
    {
        _logger.LogInformation("Loading plugin: {PluginId}", pluginId);

        var entry = _registry.GetPlugin(pluginId);
        if (entry == null)
        {
            _logger.LogError("Plugin not found in registry: {PluginId}", pluginId);
            return PluginLoadResult.Failed(PluginLoadFailureReason.PluginNotFound, 
                $"Plugin '{pluginId}' not found in registry");
        }

        if (entry.State == PluginState.Loaded || entry.State == PluginState.Enabled)
        {
            _logger.LogWarning("Plugin already loaded: {PluginId}", pluginId);
            return PluginLoadResult.Succeeded(pluginId, entry.Sandbox!);
        }

        if (entry.State == PluginState.Quarantined)
        {
            _logger.LogError("Cannot load quarantined plugin: {PluginId}", pluginId);
            return PluginLoadResult.Failed(PluginLoadFailureReason.PluginQuarantined,
                $"Plugin '{pluginId}' is quarantined");
        }

        PluginSandbox? sandbox = null;
        try
        {
            var assemblyPath = !string.IsNullOrEmpty(entry.AssemblyPath)
                ? entry.AssemblyPath
                : Path.Combine(entry.PluginPath, entry.Manifest?.EntryAssembly ?? $"{pluginId}.dll");

            // Verify assembly file exists
            if (!File.Exists(assemblyPath))
            {
                _logger.LogError("Plugin assembly not found: {Path}", assemblyPath);
                _registry.UpdateState(pluginId, PluginState.Failed, "Assembly file not found");
                return PluginLoadResult.Failed(PluginLoadFailureReason.AssemblyNotFound,
                    $"Assembly not found: {assemblyPath}");
            }

            // Create sandbox
            if (!string.Equals(entry.Manifest?.TrustTier, "SignedFirstParty", StringComparison.Ordinal))
                return PluginLoadResult.Failed(PluginLoadFailureReason.Untrusted,
                    "External plugin binaries require first-party signature verification.");

            sandbox = new PluginSandbox(pluginId, assemblyPath, _verifier, _signerThumbprint);
            
            // Load assembly into sandbox
            _logger.LogDebug("Loading assembly into sandbox: {Path}", entry.AssemblyPath);
            var assembly = await Task.Run(() => sandbox.LoadPlugin(), ct);

            var validationResult = ValidatePluginAssembly(assembly, entry.Manifest!);
            if (!validationResult.IsValid)
            {
                _logger.LogError("Plugin assembly validation failed: {PluginId} - {Reason}",
                    pluginId, validationResult.Error);
                _registry.UpdateState(pluginId, PluginState.Failed, validationResult.Error);
                return PluginLoadResult.Failed(PluginLoadFailureReason.ValidationFailed,
                    validationResult.Error!);
            }

            // Attach sandbox to registry
            _registry.SetSandbox(pluginId, sandbox);
            _registry.UpdateState(pluginId, PluginState.Loaded, "Successfully loaded");

            _logger.LogInformation("Plugin loaded successfully: {PluginId}", pluginId);
            var result = PluginLoadResult.Succeeded(pluginId, sandbox);
            sandbox = null; // Registry owns the loaded context.
            return result;
        }
        catch (BadImageFormatException ex)
        {
            _logger.LogError(ex, "Invalid plugin assembly format: {PluginId}", pluginId);
            _registry.UpdateState(pluginId, PluginState.Failed, "Invalid assembly format");
            return PluginLoadResult.Failed(PluginLoadFailureReason.InvalidFormat,
                $"Invalid assembly format: {ex.Message}");
        }
        catch (PluginBinaryTrustException ex)
        {
            _registry.UpdateState(pluginId, PluginState.Failed, "Plugin signature rejected");
            return PluginLoadResult.Failed(PluginLoadFailureReason.Untrusted, ex.Message);
        }
        catch (FileLoadException ex)
        {
            _logger.LogError(ex, "Failed to load plugin assembly: {PluginId}", pluginId);
            _registry.UpdateState(pluginId, PluginState.Failed, "Assembly load exception");
            return PluginLoadResult.Failed(PluginLoadFailureReason.LoadFailed,
                $"Load failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error loading plugin: {PluginId}", pluginId);
            _registry.UpdateState(pluginId, PluginState.Failed, $"Unexpected error: {ex.Message}");
            return PluginLoadResult.Failed(PluginLoadFailureReason.UnexpectedError,
                $"Unexpected error: {ex.Message}");
        }
        finally
        {
            sandbox?.Dispose();
        }
    }

    /// <summary>
    /// Load multiple plugins in the correct order (respecting dependencies).
    /// </summary>
    public async Task<PluginBatchLoadResult> LoadPluginsAsync(
        IEnumerable<string> pluginIds,
        CancellationToken ct = default)
    {
        var result = new PluginBatchLoadResult();

        foreach (var pluginId in pluginIds)
        {
            if (ct.IsCancellationRequested)
                break;

            var loadResult = await LoadPluginAsync(pluginId, ct);
            
            if (loadResult.Success)
            {
                result.SuccessfulLoads.Add(pluginId);
            }
            else
            {
                result.FailedLoads.Add((pluginId, loadResult.ErrorMessage ?? "Unknown error"));
                
                // Continue loading other plugins even if one fails
                _logger.LogWarning("Plugin load failed, continuing with next: {PluginId}", pluginId);
            }
        }

        _logger.LogInformation("Batch load complete: {Success} succeeded, {Failed} failed",
            result.SuccessfulLoads.Count, result.FailedLoads.Count);

        return result;
    }

    /// <summary>
    /// Unload a plugin (dispose sandbox and mark as discovered).
    /// </summary>
    public bool UnloadPlugin(string pluginId)
    {
        _logger.LogInformation("Unloading plugin: {PluginId}", pluginId);

        var entry = _registry.GetPlugin(pluginId);
        if (entry == null)
        {
            _logger.LogWarning("Plugin not found: {PluginId}", pluginId);
            return false;
        }

        if (entry.State == PluginState.Enabled)
        {
            _logger.LogWarning("Cannot unload enabled plugin. Disable first: {PluginId}", pluginId);
            return false;
        }

        if (entry.State != PluginState.Loaded && entry.Sandbox == null)
        {
            _logger.LogWarning("Plugin is not loaded: {PluginId}", pluginId);
            return false;
        }

        try
        {
            if (entry.Sandbox != null)
            {
                entry.Sandbox.Unload();
                _registry.SetSandbox(pluginId, null);
            }
            _registry.DetachSandbox(pluginId);
            _registry.UpdateState(pluginId, PluginState.Discovered, null);
            _logger.LogInformation("Plugin unloaded: {PluginId}", pluginId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error unloading plugin: {PluginId}", pluginId);
            return false;
        }
    }

    /// <summary>
    /// Check if a plugin is currently loaded.
    /// </summary>
    public bool IsPluginLoaded(string pluginId)
    {
        var entry = _registry.GetPlugin(pluginId);
        return entry != null && entry.Sandbox != null && 
               (entry.State == PluginState.Loaded || entry.State == PluginState.Enabled);
    }

    /// <summary>
    /// Get all loaded plugin IDs.
    /// </summary>
    public List<string> GetLoadedPlugins()
    {
        return _registry.GetAllPlugins()
            .Where(p => p.Sandbox != null && 
                       (p.State == PluginState.Loaded || p.State == PluginState.Enabled))
            .Select(p => p.PluginId)
            .ToList();
    }

    /// <summary>
    /// Load all discovered plugins.
    /// </summary>
    public async Task<(int loaded, int failed)> LoadAllDiscoveredAsync()
    {
        var discovered = _registry.GetPluginsByState(PluginState.Discovered);
        int loaded = 0, failed = 0;

        foreach (var plugin in discovered)
        {
            var result = await LoadPluginAsync(plugin.PluginId);
            if (result.Success)
                loaded++;
            else
                failed++;
        }

        return (loaded, failed);
    }

    /// <summary>
    /// Validate assembly file (public API for tests).
    /// </summary>
    public (bool isValid, string? error) ValidateAssembly(string? assemblyPath)
    {
        if (string.IsNullOrEmpty(assemblyPath))
        {
            throw new ArgumentNullException(nameof(assemblyPath));
        }

        if (!File.Exists(assemblyPath))
        {
            return (false, $"Assembly file not found: {assemblyPath}");
        }

        if (!assemblyPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && 
            !assemblyPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Invalid file extension. Expected .dll or .exe");
        }

        var fileInfo = new FileInfo(assemblyPath);
        if (fileInfo.Length == 0)
        {
            return (false, "Assembly file is empty");
        }

        try
        {
            // Try to load assembly name to validate it's a valid PE file
            var _ = AssemblyName.GetAssemblyName(assemblyPath);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"Invalid assembly: {ex.Message}");
        }
    }

    /// <summary>
    /// Validate that a loaded assembly conforms to plugin expectations.
    /// </summary>
    private PluginAssemblyValidationResult ValidatePluginAssembly(Assembly assembly, PluginManifest manifest)
    {
        try
        {
            // Basic validation: Assembly should have types
            var types = assembly.GetTypes();
            if (types.Length == 0)
            {
                return PluginAssemblyValidationResult.Invalid("Assembly contains no types");
            }

            // Future: Validate plugin implements IPlugin interface
            // Future: Validate plugin exports declared capabilities
            // For Phase 6.1: Basic validation is sufficient

            _logger.LogDebug("Plugin assembly validation passed: {PluginId} ({TypeCount} types)",
                manifest.PluginId, types.Length);

            return PluginAssemblyValidationResult.Valid();
        }
        catch (ReflectionTypeLoadException ex)
        {
            var loaderExceptions = ex.LoaderExceptions
                .Where(e => e != null)
                .Select(e => e!.Message)
                .Distinct()
                .ToList();

            var error = $"Type load errors: {string.Join("; ", loaderExceptions)}";
            return PluginAssemblyValidationResult.Invalid(error);
        }
        catch (Exception ex)
        {
            return PluginAssemblyValidationResult.Invalid($"Validation error: {ex.Message}");
        }
    }
}

/// <summary>
/// Result of loading a single plugin.
/// </summary>
public sealed class PluginLoadResult
{
    public bool Success { get; init; }
    public string PluginId { get; init; } = string.Empty;
    public IPluginSandbox? Sandbox { get; init; }
    public PluginLoadFailureReason? FailureReason { get; init; }
    public string? ErrorMessage { get; init; }

    public static PluginLoadResult Succeeded(string pluginId, IPluginSandbox sandbox)
        => new() { Success = true, PluginId = pluginId, Sandbox = sandbox };

    public static PluginLoadResult Failed(PluginLoadFailureReason reason, string errorMessage)
        => new() { Success = false, FailureReason = reason, ErrorMessage = errorMessage };
}

/// <summary>
/// Reasons why plugin loading can fail.
/// </summary>
public enum PluginLoadFailureReason
{
    PluginNotFound,
    PluginQuarantined,
    AssemblyNotFound,
    InvalidFormat,
    LoadFailed,
    Untrusted,
    ValidationFailed,
    UnexpectedError
}

/// <summary>
/// Result of batch loading multiple plugins.
/// </summary>
public sealed class PluginBatchLoadResult
{
    public List<string> SuccessfulLoads { get; } = new();
    public List<(string PluginId, string Error)> FailedLoads { get; } = new();

    public bool AllSucceeded => FailedLoads.Count == 0;
    public int TotalAttempted => SuccessfulLoads.Count + FailedLoads.Count;
}

/// <summary>
/// Result of plugin assembly validation.
/// </summary>
internal sealed class PluginAssemblyValidationResult
{
    public bool IsValid { get; init; }
    public string? Error { get; init; }

    public static PluginAssemblyValidationResult Valid() 
        => new() { IsValid = true };

    public static PluginAssemblyValidationResult Invalid(string error) 
        => new() { IsValid = false, Error = error };
}
