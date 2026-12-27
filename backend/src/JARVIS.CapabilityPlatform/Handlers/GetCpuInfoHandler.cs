using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using JARVIS.Infrastructure.Diagnostics;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-012 — GetCpuInfo
/// Returns current CPU usage percentage.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Shares its reading with GetSystemHealthReportHandler.
/// </summary>
public sealed class GetCpuInfoHandler : CapabilityHandlerBase<GetCpuInfoArgs>
{
    public GetCpuInfoHandler(ILogger<GetCpuInfoHandler> logger) : base(logger) { }

    /// <summary>Reads CPU usage in percent, or -1 when the counter is unavailable. Replaceable in tests.</summary>
    internal Func<double> ReadCpuUsage { get; init; } = CpuUsage.Read;

    protected override Task<CapabilityResult> ExecuteAsync(
        GetCpuInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var cpuUsagePercent = ReadCpuUsage();

            sw.Stop();
            // F37: -1 is the "counter unavailable" sentinel; reporting it as success told the
            // user "CPU usage: -1%".
            if (double.IsNaN(cpuUsagePercent) || cpuUsagePercent < 0 || cpuUsagePercent > 100)
            {
                Logger.LogWarning("[CAP-SYS-012] CPU usage unavailable (read {Cpu})", cpuUsagePercent);
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown, "I couldn't read the CPU usage from Windows.", sw.Elapsed));
            }
            Logger.LogDebug("[CAP-SYS-012] CPU usage: {Cpu}%", cpuUsagePercent);

            return Task.FromResult(CapabilityResult.Success(
                new { cpuUsagePercent }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-012] Failed to get CPU info");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"CPU info error: {ex.Message}", sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetCpuInfo,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get CPU Info",
        Description      = "Returns current CPU usage percentage.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous system query.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetCpuInfoArgs
{
    // No required arguments
}
