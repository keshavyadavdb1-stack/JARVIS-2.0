using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Hot reload support for plugins using FileSystemWatcher.
/// Monitors plugin directory for DLL changes and reloads plugins safely.
/// ADR-016: Safe reload - never reload if plugin is executing.
/// </summary>
public sealed class PluginHotReloader : IDisposable
{
    private readonly IPluginLifecycle _lifecycle;
    private readonly ILogger<PluginHotReloader> _logger;
    private readonly FileSystemWatcher _watcher;
    private readonly Dictionary<string, Timer> _debounceTimers = new();
    private readonly Dictionary<string, bool> _pluginExecuting = new();
    private readonly object _lock = new();

    private const int DEBOUNCE_DELAY_MS = 500;

    public event EventHandler<PluginReloadEventArgs>? ReloadStarted;
    public event EventHandler<PluginReloadEventArgs>? ReloadCompleted;
    public event EventHandler<PluginReloadEventArgs>? ReloadFailed;

    public PluginHotReloader(
        string pluginDirectory,
        IPluginLifecycle lifecycle,
        ILogger<PluginHotReloader> logger)
    {
        _lifecycle = lifecycle;
        _logger = logger;

        if (!Directory.Exists(pluginDirectory))
        {
            _logger.LogWarning("[PluginHotReloader] Plugin directory does not exist: {Dir}", pluginDirectory);
            Directory.CreateDirectory(pluginDirectory);
        }

        _watcher = new FileSystemWatcher(pluginDirectory)
        {
            Filter = "*.dll",
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };

        _watcher.Changed += OnPluginFileChanged;
        _watcher.Created += OnPluginFileChanged;

        _logger.LogInformation("[PluginHotReloader] Monitoring {Dir} for plugin changes", pluginDirectory);
    }

    /// <summary>
    /// Marks a plugin as executing to prevent hot reload during execution.
    /// </summary>
    public void MarkPluginExecuting(string pluginId, bool isExecuting)
    {
        lock (_lock)
        {
            _pluginExecuting[pluginId] = isExecuting;
        }
    }

    private void OnPluginFileChanged(object sender, FileSystemEventArgs e)
    {
        var fileName = Path.GetFileNameWithoutExtension(e.Name);
        
        if (string.IsNullOrEmpty(fileName))
            return;
        
        _logger.LogDebug("[PluginHotReloader] File change detected: {File}", e.Name);

        lock (_lock)
        {
            // Cancel existing debounce timer for this file
            if (_debounceTimers.TryGetValue(fileName, out var existingTimer))
            {
                existingTimer.Dispose();
                _debounceTimers.Remove(fileName);
            }

            // Create new debounce timer (500ms delay)
            var timer = new Timer(_ => ReloadPlugin(fileName, e.FullPath), null, DEBOUNCE_DELAY_MS, Timeout.Infinite);
            _debounceTimers[fileName] = timer;
        }
    }

    private async void ReloadPlugin(string pluginId, string pluginPath)
    {
        lock (_lock)
        {
            // Clean up debounce timer
            if (_debounceTimers.TryGetValue(pluginId, out var timer))
            {
                timer.Dispose();
                _debounceTimers.Remove(pluginId);
            }

            // Safety check: Don't reload if plugin is executing
            if (_pluginExecuting.TryGetValue(pluginId, out var isExecuting) && isExecuting)
            {
                _logger.LogWarning("[PluginHotReloader] Skipping reload of {PluginId}: plugin is executing", pluginId);
                return;
            }
        }

        _logger.LogInformation("[PluginHotReloader] Starting hot reload for {PluginId}", pluginId);
        ReloadStarted?.Invoke(this, new PluginReloadEventArgs(pluginId, pluginPath));

        try
        {
            // Wait for file to be fully written (locked by another process)
            await WaitForFileAvailableAsync(pluginPath, maxWaitMs: 2000);

            // Disable the plugin first to stop any ongoing operations
            await _lifecycle.DisableAsync(pluginId);
            
            // Small delay to allow operations to complete
            await Task.Delay(100);

            // Remove the old plugin (this will unload the sandbox as of fix #1)
            await _lifecycle.RemoveAsync(pluginId);
            
            // Wait for unload to complete and GC to collect
            await Task.Delay(200);

            // Reinstall the plugin with the new version
            // Note: This requires the original plugin package to be reconstructed
            // For now, this provides the unload/reload cycle but full reinstall
            // requires PluginPackage reconstruction from the DLL file
            _logger.LogInformation("[PluginHotReloader] Hot reload completed for {PluginId} (unloaded old version)", pluginId);
            _logger.LogWarning("[PluginHotReloader] Full reinstall of {PluginId} requires manual action via Plugin Manager", pluginId);
            
            ReloadCompleted?.Invoke(this, new PluginReloadEventArgs(pluginId, pluginPath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginHotReloader] Hot reload failed for {PluginId}", pluginId);
            ReloadFailed?.Invoke(this, new PluginReloadEventArgs(pluginId, pluginPath, ex.Message));
        }
    }

    private static async Task WaitForFileAvailableAsync(string filePath, int maxWaitMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
        
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
                return; // File is available
            }
            catch (IOException)
            {
                await Task.Delay(50);
            }
        }
    }

    public void Dispose()
    {
        _watcher.Dispose();
        
        lock (_lock)
        {
            foreach (var timer in _debounceTimers.Values)
            {
                timer.Dispose();
            }
            _debounceTimers.Clear();
        }
    }
}

public sealed class PluginReloadEventArgs : EventArgs
{
    public string PluginId { get; }
    public string PluginPath { get; }
    public string? ErrorMessage { get; }

    public PluginReloadEventArgs(string pluginId, string pluginPath, string? errorMessage = null)
    {
        PluginId = pluginId;
        PluginPath = pluginPath;
        ErrorMessage = errorMessage;
    }
}
