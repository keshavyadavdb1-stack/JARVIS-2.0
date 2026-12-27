using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-016 — ListProcesses
/// Returns a list of running processes with memory and CPU information.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Uses Process.GetProcesses() to enumerate running processes.
/// Filters out inaccessible processes and limits results to top N by memory.
/// </summary>
public sealed class ListProcessesHandler : CapabilityHandlerBase<ListProcessesArgs>
{
    public ListProcessesHandler(ILogger<ListProcessesHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(
        ListProcessesArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var limit = args.Limit ?? 100;
            var processes = GetProcesses(limit);

            sw.Stop();
            Logger.LogDebug("[CAP-SYS-016] Listed {Count} processes", processes.Count);

            return Task.FromResult(CapabilityResult.Success(
                new { processes, limit }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-016] Failed to list processes");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Process list error: {ex.Message}", sw.Elapsed));
        }
    }

    private static List<ProcessInfo> GetProcesses(int limit)
    {
        var processes = new List<ProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var memoryMb = process.WorkingSet64 / (1024.0 * 1024.0);
                var cpuTimeSeconds = process.TotalProcessorTime.TotalSeconds;

                processes.Add(new ProcessInfo(
                    Pid: process.Id,
                    Name: process.ProcessName,
                    MemoryMb: Math.Round(memoryMb, 1),
                    CpuTimeSeconds: Math.Round(cpuTimeSeconds, 1)));
            }
            catch
            {
                // Access denied or process exited - skip
            }
            finally
            {
                process.Dispose();
            }
        }

        // Order by memory descending, take top N
        return processes
            .Where(p => p.MemoryMb >= 0)
            .OrderByDescending(p => p.MemoryMb)
            .Take(limit)
            .ToList();
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ListProcesses,
        Version          = SemanticVersion.V1,
        DisplayName      = "List Processes",
        Description      = "Returns a list of running processes with memory and CPU information.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous process enumeration.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record ListProcessesArgs
{
    public int? Limit { get; init; }  // Default: 100
}

public sealed record ProcessInfo(
    int Pid, string Name, double MemoryMb, double CpuTimeSeconds);
