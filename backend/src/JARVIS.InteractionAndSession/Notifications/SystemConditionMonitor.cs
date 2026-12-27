using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;

namespace JARVIS.InteractionAndSession.Notifications;

/// <summary>Event published when a system condition crosses a monitored threshold.</summary>
public sealed record SystemConditionEvent : JarvisEventBase
{
    /// <summary>Type of condition that was detected (maps to NotificationTriggerType).</summary>
    public required string ConditionType { get; init; }
    /// <summary>Observed value at the time of detection.</summary>
    public required double CurrentValue { get; init; }
    /// <summary>The threshold that was crossed.</summary>
    public required double ThresholdValue { get; init; }
    /// <summary>Human-readable description.</summary>
    public required string Message { get; init; }
}

/// <summary>
/// Background monitor that polls CPU, disk, and network every 30 seconds.
/// Publishes <see cref="SystemConditionEvent"/> on <see cref="IEventBus"/> when a condition
/// threshold is crossed.
/// </summary>
[SupportedOSPlatform("windows")]
public class SystemConditionMonitor : IDisposable
{
    private readonly IEventBus _eventBus;
    private readonly ILogger<SystemConditionMonitor> _logger;
    private Timer? _timer;
    private PerformanceCounter? _cpuCounter;
    private bool _lastNetworkStatus = true;

    // Thresholds
    private const double CpuThresholdPercent = 90.0;
    private const double DiskThresholdGb     = 5.0;

    public SystemConditionMonitor(IEventBus eventBus, ILogger<SystemConditionMonitor> logger)
    {
        _eventBus = eventBus;
        _logger   = logger;
    }

    /// <summary>Starts the 30-second polling loop.</summary>
    public void Start()
    {
        // Windows can take several seconds to load its performance counters, and the first poll is
        // 30 seconds away, so startup does not wait for them.
        _ = Task.Run(() =>
        {
            try
            {
                var counter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                counter.NextValue(); // first call always returns 0 — discard
                _cpuCounter = counter;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[SystemConditionMonitor] Could not initialize CPU performance counter — CPU monitoring disabled");
            }
        });

        _timer = new Timer(PollAsync, null,
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        _logger.LogInformation("[SystemConditionMonitor] Started — polling every 30 seconds");
    }

    private async void PollAsync(object? _)
    {
        try
        {
            CheckCpu();
            CheckDisk();
            await CheckNetworkAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[SystemConditionMonitor] Polling cycle error");
        }
    }

    private void CheckCpu()
    {
        if (_cpuCounter is null) return;
        try
        {
            double cpu = _cpuCounter.NextValue();
            PublishCpuEvent(cpu);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "CPU check failed"); }
    }

    /// <summary>
    /// Testability hook: publishes a CPU threshold event if <paramref name="cpu"/> &gt;= threshold.
    /// Protected so test subclasses can simulate readings without a PerformanceCounter.
    /// </summary>
    protected void PublishCpuEvent(double cpu)
    {
        if (cpu >= CpuThresholdPercent)
        {
            _eventBus.Publish(new SystemConditionEvent
            {
                ConditionType  = "CpuThreshold",
                CurrentValue   = cpu,
                ThresholdValue = CpuThresholdPercent,
                Message        = $"CPU usage is {cpu:F1}% (threshold {CpuThresholdPercent}%)"
            });
        }
    }

    private void CheckDisk()
    {
        try
        {
            var systemRoot = Path.GetPathRoot(
                Environment.GetFolderPath(Environment.SpecialFolder.System)) ?? "C:\\";
            var systemDrive = DriveInfo.GetDrives()
                .FirstOrDefault(d => d.IsReady &&
                                     d.DriveType == DriveType.Fixed &&
                                     d.RootDirectory.FullName.StartsWith(
                                         systemRoot,
                                         StringComparison.OrdinalIgnoreCase));
            if (systemDrive is null) return;

            double freeGb = systemDrive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            if (freeGb < DiskThresholdGb)
            {
                _eventBus.Publish(new SystemConditionEvent
                {
                    ConditionType  = "DiskThreshold",
                    CurrentValue   = freeGb,
                    ThresholdValue = DiskThresholdGb,
                    Message        = $"System drive has only {freeGb:F2} GB free (threshold {DiskThresholdGb} GB)"
                });
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Disk check failed"); }
    }

    private Task CheckNetworkAsync()
    {
        try
        {
            bool isUp = NetworkInterface.GetIsNetworkAvailable();
            if (!isUp && _lastNetworkStatus)
            {
                _eventBus.Publish(new SystemConditionEvent
                {
                    ConditionType  = "NetworkDown",
                    CurrentValue   = 0,
                    ThresholdValue = 1,
                    Message        = "Network connectivity has been lost."
                });
            }
            _lastNetworkStatus = isUp;
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Network check failed"); }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _timer?.Dispose();
        _cpuCounter?.Dispose();
    }
}
