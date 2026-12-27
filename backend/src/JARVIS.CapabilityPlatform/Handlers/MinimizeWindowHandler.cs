using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-004 — MinimizeWindow
/// Minimizes a running application window using Win32 APIs.
///
/// Risk: Low (no data modification, reversible by user). Idempotent: yes.
///
/// Argument contract:
///   { "windowPattern": string }   — partial title match (case-insensitive)
///   { "processName": string? }    — process name filter (optional, e.g. "notepad")
/// </summary>
public sealed class MinimizeWindowHandler : CapabilityHandlerBase<MinimizeWindowArgs>
{
    public MinimizeWindowHandler(ILogger<MinimizeWindowHandler> logger) : base(logger) { }

    internal WindowSurface Windows { get; init; } = WindowSurface.Real;

    protected override async Task<CapabilityResult> ExecuteAsync(MinimizeWindowArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // BUG-002 FIX: Support active/foreground window when pattern is generic or empty
        bool useActiveWindow = string.IsNullOrWhiteSpace(args.WindowPattern) &&
                              string.IsNullOrWhiteSpace(args.ProcessName);
        
        // Also treat generic placeholders as "active window" request
        if (!useActiveWindow && args.WindowPattern != null)
        {
            var genericPatterns = new[] { "window", "active window", "current window", "foreground window", "this window" };
            useActiveWindow = genericPatterns.Any(p => args.WindowPattern.Equals(p, StringComparison.OrdinalIgnoreCase));
        }

        var match = useActiveWindow
            ? WindowTargets.ResolveForeground(Windows)
            : await WindowTargets.ResolveAsync(Windows, args.WindowPattern, args.ProcessName, ct);

        if (match.Kind == WindowMatchKind.OwnWindow)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "JARVIS won't minimize its own window.", sw.Elapsed);

        if (!match.Found)
        {
            sw.Stop();
            if (useActiveWindow)
                return CapabilityResult.Failure(
                    CapabilityFailureCause.NotFound,
                    "No active window found. Try specifying a window name.");
            Logger.LogWarning("[CAP-WIN-004] No window found matching '{Pattern}' after 3 attempts",
                args.WindowPattern ?? args.ProcessName);
            return CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"No window found matching '{args.WindowPattern ?? args.ProcessName}' after 3 attempts. " +
                "The application may not be running or may be minimized.");
        }

        var target = match.Handle;
        var title = TitleOf(target, match);

        try
        {
            Logger.LogDebug("[CAP-WIN-004] Found window: hWnd={Handle:X}, title='{Title}'", (long)target, title);

            if (!Windows.IsWindow(target))
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' is no longer open.", sw.Elapsed);
            }

            if (Windows.IsMinimized(target))
            {
                sw.Stop();
                return CapabilityResult.Success(new
                {
                    windowTitle = title,
                    state = "minimized",
                    alreadySatisfied = true,
                    message = $"{title} is already minimized."
                }, sw.Elapsed);
            }

            // Force window to foreground first for better success rate
            Windows.SetForeground(target);
            Windows.Sleep(50);

            // ShowWindow returns the previous visibility state, not whether the window reached
            // the requested state. The postcondition below is the authoritative check.
            Windows.ShowWindow(target, WindowTargets.SW_MINIMIZE);

            var reached = await WindowTargets.WaitForStateAsync(Windows, target,
                () => Windows.IsMinimized(target), ct);

            if (!reached && Windows.IsWindow(target))
            {
                // Fallback: Use SendMessage with WM_SYSCOMMAND SC_MINIMIZE
                Windows.SendMinimize(target);
                reached = await WindowTargets.WaitForStateAsync(Windows, target,
                    () => Windows.IsMinimized(target), ct);
            }

            sw.Stop();

            if (!Windows.IsWindow(target))
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' closed before it could be minimized.", sw.Elapsed);

            if (!reached)
            {
                Logger.LogWarning("[CAP-WIN-004] Window did not reach minimized state: '{Title}'", title);
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows didn't minimize {title}.", sw.Elapsed);
            }

            Logger.LogInformation("[CAP-WIN-004] Minimized window: '{Title}'", title);
            return CapabilityResult.Success(new
            {
                windowTitle = title,
                state = "minimized",
                alreadySatisfied = false,
                message = $"Minimized {title}."
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-004] Failed to minimize window");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private string TitleOf(IntPtr target, WindowMatch match)
    {
        var title = Windows.Title(target);
        return string.IsNullOrWhiteSpace(title) ? match.Title : title;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.MinimizeWindow,
        Version          = SemanticVersion.V1,
        DisplayName      = "Minimize Window",
        Description      = "Minimizes a running application window.",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "WIN.Manage",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(2),
        MaxTimeout       = TimeSpan.FromSeconds(5),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous Win32 call — completes in <5ms.",
        SupportsCompensation         = true,
        CompensationCapabilityId     = CapabilityId.RestoreWindow,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record MinimizeWindowArgs
{
    public string? WindowPattern { get; init; }
    public string? ProcessName   { get; init; }
}
