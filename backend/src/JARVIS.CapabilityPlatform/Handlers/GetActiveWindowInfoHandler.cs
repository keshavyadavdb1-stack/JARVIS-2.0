using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-UI-001 — GetActiveWindowInfo
/// Returns the title, process name, PID, bounds, automationId and class name of
/// the current foreground window.
///
/// Risk: Low — read-only. No side effects.
/// Idempotent: Yes.
///
/// Uses Win32 GetForegroundWindow + GetWindowText + GetWindowRect via
/// UiAutomationHelper, supplemented by AutomationElement for richer metadata.
///
/// Argument contract: none.
/// </summary>
public sealed class GetActiveWindowInfoHandler : CapabilityHandlerBase<GetActiveWindowInfoArgs>
{
    public GetActiveWindowInfoHandler(ILogger<GetActiveWindowInfoHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(GetActiveWindowInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var info = UiAutomationHelper.GetForegroundWindowInfo();
            sw.Stop();

            if (string.IsNullOrEmpty(info.Title))
            {
                Logger.LogInformation("[CAP-UI-001] No active window");
                return Task.FromResult(CapabilityResult.Success(
                    new { active = false }, sw.Elapsed));
            }

            Logger.LogInformation("[CAP-UI-001] Active window: '{Title}' ({Process}, PID {Pid})",
                info.Title, info.ProcessName, info.ProcessId);

            return Task.FromResult(CapabilityResult.Success(new
            {
                active       = true,
                title        = info.Title,
                processName  = info.ProcessName,
                processId    = info.ProcessId,
                automationId = info.AutomationId,
                className    = info.ClassName,
                bounds       = new { x = info.Bounds.X, y = info.Bounds.Y,
                                     width = info.Bounds.Width, height = info.Bounds.Height }
            }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-UI-001] Failed to get active window info");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.GetActiveWindowInfo,
        Version             = SemanticVersion.V1,
        DisplayName         = "Get Active Window Info",
        Description         = "Returns the title, process, and bounds of the current foreground window.",
        CategoryCode        = "UI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "UI.Read",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(5),
        MaxTimeout          = TimeSpan.FromSeconds(10),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = true,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetActiveWindowInfoArgs;
