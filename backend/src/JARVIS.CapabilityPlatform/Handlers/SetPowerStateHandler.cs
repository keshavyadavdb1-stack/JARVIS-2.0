using System.Diagnostics;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-003 — SetPowerState
/// Initiates Windows power state transitions: Shutdown, Restart, Sleep, Lock, Hibernate.
///
/// Risk: HIGH — irreversible (shutdown/restart terminate all processes).
/// IdempotencyClass: NonIdempotent — never auto-retry.
/// Compensation: none (no undo for a shutdown).
///
/// Argument contract:
///   { "state": "Shutdown" | "Restart" | "Sleep" | "Lock" | "Hibernate" }
///   { "delaySeconds": int? }   — grace period before action (default 0 for Lock, 10 for power ops)
///   { "force": bool? }         — force-close apps (default false — always ask apps to close first)
///
/// INVARIANT: The IFC-PT-01 High-tier confirmation prompt fires for Shutdown/Restart/Hibernate.
///            Lock and Sleep are Medium-tier and only prompt once per session.
///
/// EXEC-003: THR-CAP-05 compliance — audit log flushed before destructive power transitions.
/// </summary>
public sealed class SetPowerStateHandler : CapabilityHandlerBase<SetPowerStateArgs>
{
    private readonly IAuditSink _auditSink;
    private readonly Action<string> _runShutdown;
    private readonly Func<bool> _hibernate;

    public SetPowerStateHandler(
        IAuditSink auditSink,
        ILogger<SetPowerStateHandler> logger)
        : this(auditSink, logger, RunShutdownCommand,
            () => SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false)) { }

    internal SetPowerStateHandler(IAuditSink auditSink, ILogger<SetPowerStateHandler> logger,
        Action<string> runShutdown, Func<bool> hibernate) : base(logger)
    {
        _auditSink = auditSink;
        _runShutdown = runShutdown;
        _hibernate = hibernate;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(
        SetPowerStateArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.State))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "SetPowerState requires 'state': Shutdown | Restart | Sleep | Lock | Hibernate");

        var state = args.State.Trim();
        int delay = args.DelaySeconds ?? (IsDestructive(state) ? 10 : 0);

        Logger.LogInformation("[CAP-SYS-003] Power state transition: {State} delay={Delay}s force={Force}",
            state, delay, args.Force ?? false);

        try
        {
            if (IsDestructive(state))
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                try
                {
                    await _auditSink.FlushAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogError(ex, "[CAP-SYS-003] Audit flush failed before {State}", state);
                    return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                        $"I did not start {state} because the audit log could not be flushed.", sw.Elapsed);
                }
                ct.ThrowIfCancellationRequested();
            }

            switch (state.ToLowerInvariant())
            {
                case "shutdown":
                    try
                    {
                        _runShutdown(args.Force ?? false ? "/s /f /t 0" : "/s /t 0");
                    }
                    catch (Exception ex)
                    {
                        // Non-idempotent: shutdown.exe spawn failed — we cannot confirm if the command was queued
                        sw.Stop();
                        Logger.LogWarning(ex, "[CAP-SYS-003] Shutdown command IPC failure");
                        return CapabilityResult.Indeterminate(
                            $"Shutdown command spawn failed: {ex.Message} — cannot confirm if system shutdown was initiated.", sw.Elapsed);
                    }
                    break;

                case "restart":
                case "reboot":
                    try
                    {
                        _runShutdown(args.Force ?? false ? "/r /f /t 0" : "/r /t 0");
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        Logger.LogWarning(ex, "[CAP-SYS-003] Restart command IPC failure");
                        return CapabilityResult.Indeterminate(
                            $"Restart command spawn failed: {ex.Message} — cannot confirm if system restart was initiated.", sw.Elapsed);
                    }
                    break;

                case "sleep":
                    await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                    try
                    {
                        if (!SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false))
                        {
                            sw.Stop();
                            return CapabilityResult.Indeterminate(
                                "SetSuspendState returned false — system may not support sleep or the request failed.", sw.Elapsed);
                        }
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        Logger.LogWarning(ex, "[CAP-SYS-003] Sleep API call failed");
                        return CapabilityResult.Indeterminate(
                            $"Sleep API error: {ex.Message} — cannot confirm if sleep was initiated.", sw.Elapsed);
                    }
                    break;

                case "hibernate":
                    try
                    {
                        if (!_hibernate())
                        {
                            sw.Stop();
                            return CapabilityResult.Indeterminate(
                                "SetSuspendState returned false — system may not support hibernation or the request failed.", sw.Elapsed);
                        }
                    }
                    catch (Exception ex)
                    {
                        sw.Stop();
                        Logger.LogWarning(ex, "[CAP-SYS-003] Hibernate API call failed");
                        return CapabilityResult.Indeterminate(
                            $"Hibernate API error: {ex.Message} — cannot confirm if hibernation was initiated.", sw.Elapsed);
                    }
                    break;

                case "lock":
                    LockWorkStation();
                    break;

                default:
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                        $"Unknown power state '{state}'. Use: Shutdown | Restart | Sleep | Lock | Hibernate");
            }

            sw.Stop();
            return CapabilityResult.Success(new { state, initiated = true }, sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"Power state transition '{state}' was cancelled before executing.", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-003] Power state transition failed: {State}", state);
            return CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege,
                $"Power state error: {ex.Message}", sw.Elapsed);
        }
    }

    private static bool IsDestructive(string state) =>
        state.ToLowerInvariant() is "shutdown" or "restart" or "reboot" or "hibernate";

    private static void RunShutdownCommand(string args)
    {
        Process.Start(new ProcessStartInfo("shutdown.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow  = true
        });
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SetPowerState,
        Version          = SemanticVersion.V1,
        DisplayName      = "Set Power State",
        Description      = "Initiates Windows power state transitions: Shutdown, Restart, Sleep, Lock, Hibernate.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.High,
        PermissionScope  = "SYS.Power.Write",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(30),
        MaxTimeout       = TimeSpan.FromSeconds(60),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetPowerStateArgs
{
    [AllowedText("Shutdown", "Restart", "Reboot", "Sleep", "Lock", "Hibernate")]
    public required string State { get; init; }
    [System.ComponentModel.DataAnnotations.Range(0, 86400)]
    public int?  DelaySeconds    { get; init; }
    public bool? Force           { get; init; }
}
