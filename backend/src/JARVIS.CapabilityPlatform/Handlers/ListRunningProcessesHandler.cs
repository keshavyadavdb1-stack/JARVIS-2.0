using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-PROC-003 — ListRunningProcesses. Read-only.</summary>
public sealed class ListRunningProcessesHandler : CapabilityHandlerBase<ListRunningProcessesArgs>
{
    public ListRunningProcessesHandler(ILogger<ListRunningProcessesHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(ListRunningProcessesArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var max = Math.Clamp(args.MaxResults ?? 50, 1, 200);
        var filter = args.NameContains?.Trim();

        var rows = Process.GetProcesses()
            .Select(p =>
            {
                try { return new { p.Id, p.ProcessName }; }
                catch { return null; }
                finally { try { p.Dispose(); } catch { /* ignore */ } }
            })
            .Where(p => p is not null)
            .Select(p => p!)
            .Where(p => string.IsNullOrEmpty(filter) ||
                        p.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Take(max)
            .ToList();

        sw.Stop();
        return Task.FromResult(CapabilityResult.Success(new { processes = rows, count = rows.Count }, sw.Elapsed));
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ListRunningProcesses,
        Version = SemanticVersion.V1,
        DisplayName = "List Running Processes",
        Description = "Lists running processes (name + pid). Read-only.",
        CategoryCode = "PROC",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "PROC.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record ListRunningProcessesArgs
{
    public string? NameContains { get; init; }
    public int? MaxResults { get; init; }
}
