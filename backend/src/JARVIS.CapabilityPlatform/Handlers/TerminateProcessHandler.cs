using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-PROC-002 — TerminateProcess
/// Terminates one or more processes by name or PID.
///
/// Risk: Medium — data loss possible if process has unsaved work.
/// IdempotencyClass: IdempotentWithKey — same request = same target, but process may already be gone.
/// Compensation: none (cannot un-terminate a process).
///
/// Argument contract:
///   { "processName": string? }   — partial name match (case-insensitive), e.g. "notepad"
///   { "pid": int? }              — exact PID
///   { "force": bool? }           — SIGKILL-equivalent; default false (graceful close first)
/// </summary>
public sealed class TerminateProcessHandler : CapabilityHandlerBase<TerminateProcessArgs>
{
    public TerminateProcessHandler(ILogger<TerminateProcessHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(
        TerminateProcessArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.ProcessName) && !args.Pid.HasValue)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "TerminateProcess requires 'processName' or 'pid'."));

        // Guard: never terminate critical system processes
        if (args.ProcessName is not null && IsProtectedProcess(args.ProcessName))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege,
                $"Process '{args.ProcessName}' is protected and cannot be terminated by JARVIS."));

        var targets = ResolveTargets(args);

        if (targets.Count == 0)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"No process found matching '{args.ProcessName ?? args.Pid?.ToString()}'."));

        var terminated = new List<string>();
        var failed     = new List<string>();

        foreach (var proc in targets)
        {
            try
            {
                var name = proc.ProcessName;
                if (args.Force == true)
                {
                    proc.Kill(entireProcessTree: false);
                }
                else
                {
                    // Graceful: request close, wait 1s, then kill
                    proc.CloseMainWindow();
                    if (!proc.WaitForExit(1000))
                        proc.Kill();
                }
                terminated.Add($"{name} (PID {proc.Id})");
                Logger.LogInformation("[CAP-PROC-002] Terminated {Name} PID={Pid}", name, proc.Id);
            }
            catch (Exception ex)
            {
                failed.Add($"{proc.ProcessName}: {ex.Message}");
                Logger.LogWarning(ex, "[CAP-PROC-002] Could not terminate PID {Pid}", proc.Id);
            }
        }

        sw.Stop();

        if (terminated.Count == 0)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege,
                $"All termination attempts failed: {string.Join("; ", failed)}", sw.Elapsed));

        if (failed.Count > 0)
            return Task.FromResult(CapabilityResult.PartialSuccess(
                $"Terminated: {string.Join(", ", terminated)}. Failed: {string.Join("; ", failed)}",
                sw.Elapsed));

        return Task.FromResult(CapabilityResult.Success(
            new { terminated, count = terminated.Count }, sw.Elapsed));
    }

    private static List<Process> ResolveTargets(TerminateProcessArgs args)
    {
        if (args.Pid.HasValue)
        {
            try { return [Process.GetProcessById(args.Pid.Value)]; }
            catch { return []; }
        }

        return Process.GetProcesses()
            .Where(p => p.ProcessName.Contains(args.ProcessName!,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static readonly HashSet<string> _protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "svchost", "explorer", "dwm", "taskmgr"
    };

    private static bool IsProtectedProcess(string name) =>
        _protected.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.TerminateProcess,
        Version          = SemanticVersion.V1,
        DisplayName      = "Terminate Process",
        Description      = "Terminates running processes by name or PID. Never terminates protected system processes.",
        CategoryCode     = "PROC",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "PROC.Terminate",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout   = TimeSpan.FromSeconds(10),
        MaxTimeout       = TimeSpan.FromSeconds(30),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Process termination is synchronous.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record TerminateProcessArgs
{
    public string? ProcessName { get; init; }
    public int?    Pid         { get; init; }
    public bool?   Force       { get; init; }
}
