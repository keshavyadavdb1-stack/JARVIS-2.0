using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using JARVIS.Infrastructure.Diagnostics;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-013 — GetMemoryInfo
/// Returns RAM usage and total memory in MB.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Reuses WMI ManagementScope query logic from GetSystemHealthReportHandler.
/// </summary>
public sealed class GetMemoryInfoHandler : CapabilityHandlerBase<GetMemoryInfoArgs>
{
    public GetMemoryInfoHandler(ILogger<GetMemoryInfoHandler> logger) : base(logger) { }

    /// <summary>Reads (total, used) RAM in MB; a value of -1 means the query failed. Replaceable in tests.</summary>
    internal Func<(long TotalMb, long UsedMb)> ReadMemory { get; init; } = () =>
    {
        var memory = SystemMemory.Read();
        return memory is { } m ? (m.TotalMb, m.UsedMb) : (-1, -1);
    };

    protected override async Task<CapabilityResult> ExecuteAsync(
        GetMemoryInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var (ramTotalMb, ramUsedMb) = await SyncHelper.RunAsync(ReadMemory, ct);

            sw.Stop();
            // F37: a failed WMI query used to come back as success with 0 MB
            // ("RAM: 0 GB used of 0 GB"), or a negative used value.
            if (ramTotalMb <= 0 || ramUsedMb < 0 || ramUsedMb > ramTotalMb)
            {
                Logger.LogWarning("[CAP-SYS-013] RAM figures unavailable (total={Total}, used={Used})", ramTotalMb, ramUsedMb);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown, "I couldn't read the memory usage from Windows.", sw.Elapsed);
            }
            Logger.LogDebug("[CAP-SYS-013] RAM: {Used}/{Total} MB", ramUsedMb, ramTotalMb);

            return CapabilityResult.Success(
                new MemoryInfoResult(ramUsedMb, ramTotalMb), sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-013] Failed to get memory info");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Memory info error: {ex.Message}", sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetMemoryInfo,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get Memory Info",
        Description      = "Returns RAM usage and total memory in MB.",
        OutputSchema     = "{ramUsedMb: integer, ramTotalMb: integer}",
        OutputType       = typeof(MemoryInfoResult),
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous WMI queries.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

internal sealed record MemoryInfoResult(long ramUsedMb, long ramTotalMb);

public sealed record GetMemoryInfoArgs
{
    // No required arguments
}
