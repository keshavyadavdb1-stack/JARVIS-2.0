using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-005 — MaximizeWindow
/// Maximizes a running application window using Win32 APIs.
///
/// Risk: Low (no data modification, reversible by user). Idempotent: yes.
///
/// Argument contract:
///   { "windowPattern": string }   — partial title match (case-insensitive)
///   { "processName": string? }    — process name filter (optional, e.g. "notepad")
/// </summary>
public sealed class MaximizeWindowHandler : CapabilityHandlerBase<MaximizeWindowArgs>
{
    public MaximizeWindowHandler(ILogger<MaximizeWindowHandler> logger) : base(logger) { }

    internal WindowSurface Windows { get; init; } = WindowSurface.Real;

    protected override async Task<CapabilityResult> ExecuteAsync(MaximizeWindowArgs args, CancellationToken ct)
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
                "JARVIS won't maximize its own window.", sw.Elapsed);

        if (!match.Found)
        {
            sw.Stop();
            if (useActiveWindow)
                return CapabilityResult.Failure(
                    CapabilityFailureCause.NotFound,
                    "No active window found. Try specifying a window name.");
            return CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"No window found matching '{args.WindowPattern ?? args.ProcessName}' after 3 attempts. " +
                "The application may not be running.");
        }

        var target = match.Handle;
        var title = TitleOf(target, match);

        try
        {
            if (!Windows.IsWindow(target))
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' is no longer open.", sw.Elapsed);
            }

            if (Windows.IsMaximized(target))
            {
                sw.Stop();
                return CapabilityResult.Success(new
                {
                    windowTitle = title,
                    state = "maximized",
                    alreadySatisfied = true,
                    message = $"{title} is already maximized."
                }, sw.Elapsed);
            }

            Windows.ShowWindow(target, WindowTargets.SW_MAXIMIZE);

            var reached = await WindowTargets.WaitForStateAsync(Windows, target,
                () => Windows.IsMaximized(target), ct);

            sw.Stop();

            if (!Windows.IsWindow(target))
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' closed before it could be maximized.", sw.Elapsed);

            if (!reached)
            {
                Logger.LogWarning("[CAP-WIN-005] Window did not reach maximized state: '{Title}'", title);
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows didn't maximize {title}.", sw.Elapsed);
            }

            Logger.LogInformation("[CAP-WIN-005] Maximized window: '{Title}'", title);
            return CapabilityResult.Success(new
            {
                windowTitle = title,
                state = "maximized",
                alreadySatisfied = false,
                message = $"Maximized {title}."
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-005] Failed to maximize window");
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
        CapabilityId     = CapabilityId.MaximizeWindow,
        Version          = SemanticVersion.V1,
        DisplayName      = "Maximize Window",
        Description      = "Maximizes a running application window.",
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

public sealed record MaximizeWindowArgs
{
    public string? WindowPattern { get; init; }
    public string? ProcessName   { get; init; }
}
