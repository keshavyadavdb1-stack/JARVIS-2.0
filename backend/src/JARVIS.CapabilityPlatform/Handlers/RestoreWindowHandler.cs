using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-006 — RestoreWindow
/// Restores a minimized or maximized window to normal state using Win32 APIs.
///
/// Risk: Low (no data modification, reversible by user). Idempotent: yes.
///
/// Argument contract:
///   { "windowPattern": string }   — partial title match (case-insensitive)
///   { "processName": string? }    — process name filter (optional, e.g. "notepad")
/// </summary>
public sealed class RestoreWindowHandler : CapabilityHandlerBase<RestoreWindowArgs>
{
    public RestoreWindowHandler(ILogger<RestoreWindowHandler> logger) : base(logger) { }

    internal WindowSurface Windows { get; init; } = WindowSurface.Real;

    protected override async Task<CapabilityResult> ExecuteAsync(RestoreWindowArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.WindowPattern) &&
            string.IsNullOrWhiteSpace(args.ProcessName))
        {
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "RestoreWindow requires 'windowPattern' or 'processName'.");
        }

        var match = await WindowTargets.ResolveAsync(Windows, args.WindowPattern, args.ProcessName, ct);

        if (match.Kind == WindowMatchKind.OwnWindow)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "JARVIS won't restore its own window.", sw.Elapsed);

        if (!match.Found)
        {
            sw.Stop();
            return CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"No window found matching '{args.WindowPattern ?? args.ProcessName}'. " +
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

            if (!Windows.IsMinimized(target) && !Windows.IsMaximized(target))
            {
                sw.Stop();
                return CapabilityResult.Success(new
                {
                    windowTitle = title,
                    state = "normal",
                    alreadySatisfied = true,
                    message = $"{title} is already restored."
                }, sw.Elapsed);
            }

            Windows.ShowWindow(target, WindowTargets.SW_RESTORE);

            var reached = await WindowTargets.WaitForStateAsync(Windows, target,
                () => !Windows.IsMinimized(target) && !Windows.IsMaximized(target) && Windows.IsVisible(target), ct);

            sw.Stop();

            if (!Windows.IsWindow(target))
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' closed before it could be restored.", sw.Elapsed);

            if (!reached)
            {
                Logger.LogWarning("[CAP-WIN-006] Window did not reach restored state: '{Title}'", title);
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows didn't restore {title}.", sw.Elapsed);
            }

            Logger.LogInformation("[CAP-WIN-006] Restored window: '{Title}'", title);
            return CapabilityResult.Success(new
            {
                windowTitle = title,
                state = "normal",
                alreadySatisfied = false,
                message = $"Restored {title}."
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-006] Failed to restore window");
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
        CapabilityId     = CapabilityId.RestoreWindow,
        Version          = SemanticVersion.V1,
        DisplayName      = "Restore Window",
        Description      = "Restores a minimized or maximized window to normal state.",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "WIN.Manage",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(2),
        MaxTimeout       = TimeSpan.FromSeconds(5),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous Win32 call — completes in <5ms.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record RestoreWindowArgs
{
    public string? WindowPattern { get; init; }
    public string? ProcessName   { get; init; }
}
