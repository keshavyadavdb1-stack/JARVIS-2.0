using System.Diagnostics;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Monitors plugin resource usage (memory and CPU time).
/// Enforces limits from configuration and quarantines violators.
/// ADR-016: Fail-closed security, aggressive resource enforcement.
/// 
/// PHASE 3: Resource monitoring infrastructure is complete.
/// 
/// NOTE: Monitoring integration requires plugin execution infrastructure.
/// Call TrackExecutionStart/End around plugin invocation when the
/// plugin runtime execution path is implemented.
/// 
/// Example integration:
///   _resourceMonitor?.TrackExecutionStart(pluginId);
///   try { /* execute plugin capability */ }
///   finally { _resourceMonitor?.TrackExecutionEnd(pluginId); }
/// </summary>
public sealed class PluginResourceMonitor : IDisposable
{
    private readonly Action<string, string> _recordFaultCallback;
    private readonly ILogger<PluginResourceMonitor> _logger;
    private readonly Dictionary<string, PluginResourceUsage> _usage = new();
    private readonly PluginResourceLimits _limits;
    private readonly Timer _monitorTimer;

    private const int MONITOR_INTERVAL_MS = 5000; // Check every 5 seconds

    public PluginResourceMonitor(
        Action<string, string> recordFaultCallback,
        ILogger<PluginResourceMonitor> logger,
        PluginResourceLimits? limits = null)
    {
        _recordFaultCallback = recordFaultCallback;
        _logger = logger;
        _limits = limits ?? PluginResourceLimits.Default;

        _monitorTimer = new Timer(_ => MonitorResourcesAsync().GetAwaiter().GetResult(),
            null, MONITOR_INTERVAL_MS, MONITOR_INTERVAL_MS);

        _logger.LogInformation("[PluginResourceMonitor] Started with limits: MaxMemory={MaxMem}MB, MaxCpu={MaxCpu}s",
            _limits.MaxMemoryBytes / 1024 / 1024, _limits.MaxCpuTime.TotalSeconds);
    }

    /// <summary>
    /// Tracks plugin execution start for CPU time monitoring.
    /// </summary>
    public void TrackExecutionStart(string pluginId)
    {
        lock (_usage)
        {
            if (!_usage.TryGetValue(pluginId, out var usage))
            {
                usage = new PluginResourceUsage { PluginId = pluginId };
                _usage[pluginId] = usage;
            }

            usage.ExecutionStartTime = DateTime.UtcNow;
            usage.CpuStartTime = Process.GetCurrentProcess().TotalProcessorTime;
        }
    }

    /// <summary>
    /// Tracks plugin execution end for CPU time monitoring.
    /// </summary>
    public void TrackExecutionEnd(string pluginId)
    {
        lock (_usage)
        {
            if (!_usage.TryGetValue(pluginId, out var usage))
                return;

            if (usage.ExecutionStartTime is null)
                return;

            var cpuEndTime = Process.GetCurrentProcess().TotalProcessorTime;
            var cpuUsed = cpuEndTime - usage.CpuStartTime;
            
            usage.TotalCpuTime += cpuUsed;
            usage.ExecutionStartTime = null;

            // Check CPU limit
            if (_limits.EnforceCpuLimit && usage.TotalCpuTime > _limits.MaxCpuTime)
            {
                _logger.LogWarning("[PluginResourceMonitor] Plugin {PluginId} exceeded CPU limit: {Used}s > {Max}s",
                    pluginId, usage.TotalCpuTime.TotalSeconds, _limits.MaxCpuTime.TotalSeconds);
                
                _ = QuarantinePluginAsync(pluginId, $"CPU limit exceeded: {usage.TotalCpuTime.TotalSeconds:F1}s");
            }
        }
    }

    /// <summary>
    /// Updates memory usage for a plugin.
    /// </summary>
    public void UpdateMemoryUsage(string pluginId, long bytes)
    {
        lock (_usage)
        {
            if (!_usage.TryGetValue(pluginId, out var usage))
            {
                usage = new PluginResourceUsage { PluginId = pluginId };
                _usage[pluginId] = usage;
            }

            usage.MemoryBytes = bytes;
            usage.LastUpdated = DateTime.UtcNow;
        }
    }

    private async Task MonitorResourcesAsync()
    {
        try
        {
            lock (_usage)
            {
                foreach (var usage in _usage.Values.ToList())
                {
                    // Check memory limit
                    if (_limits.EnforceMemoryLimit && usage.MemoryBytes > _limits.MaxMemoryBytes)
                    {
                        _logger.LogWarning("[PluginResourceMonitor] Plugin {PluginId} exceeded memory limit: {Used}MB > {Max}MB",
                            usage.PluginId, usage.MemoryBytes / 1024 / 1024, _limits.MaxMemoryBytes / 1024 / 1024);
                        
                        _ = QuarantinePluginAsync(usage.PluginId,
                            $"Memory limit exceeded: {usage.MemoryBytes / 1024 / 1024}MB");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginResourceMonitor] Error during resource monitoring");
        }
    }

    private async Task QuarantinePluginAsync(string pluginId, string reason)
    {
        try
        {
            _recordFaultCallback(pluginId, $"ResourceLimitExceeded: {reason}");
            _logger.LogWarning("[PluginResourceMonitor] Quarantined plugin {PluginId}: {Reason}", pluginId, reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginResourceMonitor] Failed to quarantine plugin {PluginId}", pluginId);
        }
    }

    /// <summary>
    /// Gets resource usage summary for all monitored plugins.
    /// </summary>
    public IReadOnlyList<PluginResourceUsage> GetUsageSummary()
    {
        lock (_usage)
        {
            return _usage.Values.ToList();
        }
    }

    public void Dispose()
    {
        _monitorTimer.Dispose();
    }
}

/// <summary>
/// Resource usage tracking for a plugin.
/// </summary>
public sealed class PluginResourceUsage
{
    public string PluginId { get; init; } = string.Empty;
    public long MemoryBytes { get; set; }
    public TimeSpan TotalCpuTime { get; set; }
    public DateTime? ExecutionStartTime { get; set; }
    public TimeSpan CpuStartTime { get; set; }
    public DateTime LastUpdated { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Configuration for plugin resource limits.
/// </summary>
public sealed record PluginResourceLimits
{
    public long MaxMemoryBytes { get; init; } = 100 * 1024 * 1024; // 100MB default
    public TimeSpan MaxCpuTime { get; init; } = TimeSpan.FromSeconds(10); // 10s default
    public bool EnforceMemoryLimit { get; init; } = true;
    public bool EnforceCpuLimit { get; init; } = true;

    public static PluginResourceLimits Default { get; } = new();
}
