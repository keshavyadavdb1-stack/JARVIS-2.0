using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Interface for plugin registry operations.
/// </summary>
public interface IPluginRegistry
{
    bool RegisterDiscovered(PluginManifest manifest, string pluginPath);
    PluginRegistryEntry? GetPlugin(string pluginId);
    IReadOnlyList<PluginRegistryEntry> GetAllPlugins();
    IReadOnlyList<PluginRegistryEntry> GetPluginsByState(PluginState state);
    bool UpdateState(string pluginId, PluginState newState, string? errorMessage = null);
    bool SetSandbox(string pluginId, IPluginSandbox? sandbox);
    bool DetachSandbox(string pluginId);
    void RecordLastActivity(string pluginId);
    PluginRegistryStatistics GetStatistics();
}

/// <summary>
/// Plugin Registry - Phase 6.1
/// Central registry tracking all discovered and loaded plugins.
/// Thread-safe for concurrent access from discovery, loading, and execution.
/// </summary>
public sealed class PluginRegistry : IPluginRegistry
{
    private readonly ConcurrentDictionary<string, PluginRegistryEntry> _plugins = new();
    private readonly ILogger<PluginRegistry> _logger;
    private readonly object _lock = new();

    public PluginRegistry(ILogger<PluginRegistry> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Register a discovered plugin.
    /// </summary>
    public bool Register(PluginDiscoveryItem discoveryItem)
    {
        if (discoveryItem?.Package == null || string.IsNullOrEmpty(discoveryItem.Package.PluginId))
        {
            _logger.LogWarning("Cannot register plugin: invalid discovery item");
            return false;
        }

        var pluginId = discoveryItem.Package.PluginId;

        var entry = new PluginRegistryEntry
        {
            PluginId = pluginId,
            Manifest = discoveryItem.Manifest!,
            Package = discoveryItem.Package,
            AssemblyPath = discoveryItem.AssemblyPath!,
            PluginDirectory = discoveryItem.PluginDirectory,
            State = PluginState.Discovered,
            DiscoveredAt = discoveryItem.DiscoveredAt,
            TrustTier = discoveryItem.Package.DeclaredTrustTier
        };

        if (_plugins.TryAdd(pluginId, entry))
        {
            _logger.LogDebug("Registered plugin: {PluginId}", pluginId);
            return true;
        }

        _logger.LogWarning("Plugin already registered: {PluginId}", pluginId);
        return false;
    }

    /// <summary>
    /// Register a discovered plugin (IPluginRegistry interface).
    /// </summary>
    public bool RegisterDiscovered(PluginManifest manifest, string pluginPath)
    {
        if (manifest == null)
        {
            throw new ArgumentNullException(nameof(manifest));
        }

        // Support both Id and PluginId
        var pluginId = manifest.Id ?? manifest.PluginId;
        if (string.IsNullOrEmpty(pluginId))
        {
            _logger.LogWarning("Cannot register plugin: missing plugin ID");
            return false;
        }

        var entry = new PluginRegistryEntry
        {
            PluginId = pluginId,
            Manifest = manifest,
            Package = new PluginPackage 
            { 
                PluginId = pluginId, 
                Version = manifest.Version ?? "1.0.0",
                DeclaredTrustTier = ParseTrustTier(manifest.TrustTier),
                AuthenticodeSignature = string.Empty,
                ManifestJson = string.Empty
            },
            AssemblyPath = Path.Combine(pluginPath, manifest.EntryAssembly ?? ""),
            PluginDirectory = pluginPath,
            State = PluginState.Discovered,
            DiscoveredAt = DateTime.UtcNow,
            TrustTier = ParseTrustTier(manifest.TrustTier),
            PluginPath = pluginPath
        };

        if (_plugins.TryAdd(pluginId, entry))
        {
            _logger.LogDebug("Registered plugin: {PluginId}", pluginId);
            return true;
        }

        _logger.LogWarning("Plugin already registered: {PluginId}", pluginId);
        return false;
    }

    private static PluginTrustTier ParseTrustTier(string? trustTier)
    {
        if (string.IsNullOrEmpty(trustTier))
            return PluginTrustTier.SignedFirstParty;
        
        return Enum.TryParse<PluginTrustTier>(trustTier, out var tier) 
            ? tier 
            : PluginTrustTier.SignedFirstParty;
    }

    /// <summary>
    /// Get a registered plugin by ID.
    /// </summary>
    public PluginRegistryEntry? GetPlugin(string pluginId)
    {
        _plugins.TryGetValue(pluginId, out var entry);
        return entry;
    }

    /// <summary>
    /// Get all registered plugins.
    /// </summary>
    public IReadOnlyList<PluginRegistryEntry> GetAllPlugins()
    {
        return _plugins.Values.ToList();
    }

    /// <summary>
    /// Get plugins by state.
    /// </summary>
    public IReadOnlyList<PluginRegistryEntry> GetPluginsByState(PluginState state)
    {
        return _plugins.Values.Where(p => p.State == state).ToList();
    }

    /// <summary>
    /// Get plugins by trust tier.
    /// </summary>
    public IReadOnlyList<PluginRegistryEntry> GetPluginsByTrustTier(PluginTrustTier tier)
    {
        return _plugins.Values.Where(p => p.TrustTier == tier).ToList();
    }

    /// <summary>
    /// Update plugin state.
    /// </summary>
    public bool UpdateState(string pluginId, PluginState newState, string? reason = null)
    {
        if (!_plugins.TryGetValue(pluginId, out var entry))
        {
            _logger.LogWarning("Cannot update state: plugin not found: {PluginId}", pluginId);
            return false;
        }

        lock (_lock)
        {
            var oldState = entry.State;
            entry.State = newState;
            entry.LastStateChange = DateTime.UtcNow;
            
            if (!string.IsNullOrEmpty(reason))
            {
                entry.StateChangeReason = reason;
                if (newState == PluginState.Failed)
                {
                    entry.LastError = reason;
                }
            }

            _logger.LogInformation("Plugin {PluginId} state: {OldState} → {NewState} ({Reason})",
                pluginId, oldState, newState, reason ?? "no reason");
        }

        return true;
    }

    /// <summary>
    /// Associate a sandbox with a plugin.
    /// </summary>
    public bool AttachSandbox(string pluginId, IPluginSandbox sandbox)
    {
        if (!_plugins.TryGetValue(pluginId, out var entry))
        {
            _logger.LogWarning("Cannot attach sandbox: plugin not found: {PluginId}", pluginId);
            return false;
        }

        lock (_lock)
        {
            entry.Sandbox = sandbox;
            entry.LoadedAt = DateTime.UtcNow;
            _logger.LogDebug("Attached sandbox to plugin: {PluginId}", pluginId);
        }

        return true;
    }

    /// <summary>
    /// Detach sandbox from a plugin (for unload/reload).
    /// </summary>
    public bool DetachSandbox(string pluginId)
    {
        if (!_plugins.TryGetValue(pluginId, out var entry))
        {
            _logger.LogWarning("Cannot detach sandbox: plugin not found: {PluginId}", pluginId);
            return false;
        }

        lock (_lock)
        {
            entry.Sandbox?.Dispose();
            entry.Sandbox = null;
            entry.LoadedAt = null;
            _logger.LogDebug("Detached sandbox from plugin: {PluginId}", pluginId);
        }

        return true;
    }

    /// <summary>
    /// Check if a plugin is registered.
    /// </summary>
    public bool IsRegistered(string pluginId)
    {
        return _plugins.ContainsKey(pluginId);
    }

    /// <summary>
    /// Unregister a plugin (removes from registry).
    /// </summary>
    public bool Unregister(string pluginId)
    {
        if (_plugins.TryRemove(pluginId, out var entry))
        {
            // Cleanup sandbox if still attached
            entry.Sandbox?.Dispose();
            _logger.LogInformation("Unregistered plugin: {PluginId}", pluginId);
            return true;
        }

        _logger.LogWarning("Cannot unregister: plugin not found: {PluginId}", pluginId);
        return false;
    }

    /// <summary>
    /// Get registry statistics.
    /// </summary>
    public PluginRegistryStats GetStats()
    {
        var plugins = _plugins.Values.ToList();
        
        return new PluginRegistryStats
        {
            TotalPlugins = plugins.Count,
            PluginsByState = plugins.GroupBy(p => p.State).ToDictionary(g => g.Key, g => g.Count()),
            PluginsByTrustTier = plugins.GroupBy(p => p.TrustTier).ToDictionary(g => g.Key, g => g.Count()),
            LoadedPlugins = plugins.Count(p => p.State == PluginState.Loaded),
            EnabledPlugins = plugins.Count(p => p.State == PluginState.Enabled),
            QuarantinedPlugins = plugins.Count(p => p.State == PluginState.Quarantined)
        };
    }

    /// <summary>
    /// Get registry statistics (IPluginRegistry interface).
    /// </summary>
    public PluginRegistryStatistics GetStatistics()
    {
        var plugins = _plugins.Values.ToList();
        
        return new PluginRegistryStatistics
        {
            TotalPlugins = plugins.Count,
            DiscoveredCount = plugins.Count(p => p.State == PluginState.Discovered),
            LoadedCount = plugins.Count(p => p.State == PluginState.Loaded),
            EnabledCount = plugins.Count(p => p.State == PluginState.Enabled),
            DisabledCount = plugins.Count(p => p.State == PluginState.Disabled),
            FailedCount = plugins.Count(p => p.State == PluginState.Failed),
            QuarantinedCount = plugins.Count(p => p.State == PluginState.Quarantined)
        };
    }

    /// <summary>
    /// Set or clear a plugin's sandbox (IPluginRegistry interface).
    /// </summary>
    public bool SetSandbox(string pluginId, IPluginSandbox? sandbox)
    {
        if (!_plugins.TryGetValue(pluginId, out var entry))
        {
            _logger.LogWarning("Cannot set sandbox: plugin not found: {PluginId}", pluginId);
            return false;
        }

        lock (_lock)
        {
            if (sandbox == null)
            {
                entry.Sandbox?.Dispose();
                entry.Sandbox = null;
                entry.LoadedAt = null;
            }
            else
            {
                entry.Sandbox = sandbox;
                entry.LoadedAt = DateTime.UtcNow;
            }
            _logger.LogDebug("Set sandbox for plugin: {PluginId}", pluginId);
        }

        return true;
    }

    /// <summary>
    /// Record last activity for a plugin (IPluginRegistry interface).
    /// </summary>
    public void RecordLastActivity(string pluginId)
    {
        if (_plugins.TryGetValue(pluginId, out var entry))
        {
            entry.LastActivity = DateTime.UtcNow;
        }
    }
}

/// <summary>
/// Registry entry for a plugin with its current state and metadata.
/// </summary>
public sealed class PluginRegistryEntry
{
    public string PluginId { get; set; } = string.Empty;
    public PluginManifest Manifest { get; set; } = null!;
    public PluginPackage Package { get; set; } = null!;
    public string AssemblyPath { get; set; } = string.Empty;
    public string PluginDirectory { get; set; } = string.Empty;
    public string PluginPath { get; set; } = string.Empty; // For IPluginRegistry interface
    public PluginState State { get; set; }
    public PluginTrustTier TrustTier { get; set; }
    public IPluginSandbox? Sandbox { get; set; }  // Changed to interface for testability
    public DateTime DiscoveredAt { get; set; }
    public DateTime? LoadedAt { get; set; }
    public DateTime LastStateChange { get; set; } = DateTime.UtcNow;
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;
    public string? StateChangeReason { get; set; }
    public string? LastError { get; set; } // For IPluginRegistry interface
    public int FaultCount { get; set; }
    public DateTime? LastFaultAt { get; set; }
    public string? LastFaultReason { get; set; }
}

/// <summary>
/// Plugin state in the registry lifecycle.
/// </summary>
public enum PluginState
{
    /// <summary>Plugin discovered but not yet loaded.</summary>
    Discovered,
    
    /// <summary>Plugin loaded into sandbox but not enabled.</summary>
    Loaded,
    
    /// <summary>Plugin enabled and ready for execution.</summary>
    Enabled,
    
    /// <summary>Plugin disabled by user or system.</summary>
    Disabled,
    
    /// <summary>Plugin quarantined due to faults (ADR-016: never self-clears).</summary>
    Quarantined,
    
    /// <summary>Plugin failed to load or validate.</summary>
    Failed
}

/// <summary>
/// Statistics about the plugin registry.
/// </summary>
public sealed record PluginRegistryStats
{
    public int TotalPlugins { get; init; }
    public Dictionary<PluginState, int> PluginsByState { get; init; } = new();
    public Dictionary<PluginTrustTier, int> PluginsByTrustTier { get; init; } = new();
    public int LoadedPlugins { get; init; }
    public int EnabledPlugins { get; init; }
    public int QuarantinedPlugins { get; init; }
}

/// <summary>
/// Statistics for IPluginRegistry interface.
/// </summary>
public sealed record PluginRegistryStatistics
{
    public int TotalPlugins { get; init; }
    public int DiscoveredCount { get; init; }
    public int LoadedCount { get; init; }
    public int EnabledCount { get; init; }
    public int DisabledCount { get; init; }
    public int FailedCount { get; init; }
    public int QuarantinedCount { get; init; }
}
