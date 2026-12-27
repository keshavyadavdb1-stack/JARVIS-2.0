using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-001 — FocusWindow
/// Brings a running application window to the foreground using Win32 APIs.
///
/// Risk: Low (no data modification, reversible by user). Idempotent: yes.
///
/// Argument contract:
///   { "windowPattern": string }   — partial title match (case-insensitive)
///   { "processName": string? }    — process name filter (optional, e.g. "notepad")
/// </summary>
public sealed class FocusWindowHandler : CapabilityHandlerBase<FocusWindowArgs>
{
    public FocusWindowHandler(ILogger<FocusWindowHandler> logger) : base(logger) { }

    internal WindowSurface Windows { get; init; } = WindowSurface.Real;

    // Seams for tests; production uses the real window APIs.
    internal Func<string?, string?, IntPtr>? FindTarget { get; init; }
    internal Action<IntPtr>? Activate { get; init; }
    internal Func<IntPtr, bool>? ConfirmForeground { get; init; }
    internal Func<IntPtr, string>? TitleOf { get; init; }

    protected override async Task<CapabilityResult> ExecuteAsync(FocusWindowArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // "next window" / "previous window": cycle through the open app windows.
        if (!string.IsNullOrWhiteSpace(args.Cycle))
        {
            var next = !args.Cycle.Trim().Equals("previous", StringComparison.OrdinalIgnoreCase);
            var switched = ShellWindowCommands.SwitchWindow(next);
            sw.Stop();
            if (switched == IntPtr.Zero)
                return CapabilityResult.Success(
                    new { message = "There is no other window to switch to." }, sw.Elapsed);
            var switchedTitle = Windows.Title(switched);
            if (!Windows.IsForeground(switched))
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows did not let me bring {switchedTitle} to the front.", sw.Elapsed);
            Logger.LogInformation("[CAP-WIN-001] Switched ({Direction}) to '{Title}'", args.Cycle, switchedTitle);
            return CapabilityResult.Success(
                new { windowTitle = switchedTitle, message = $"Switched to {switchedTitle}." }, sw.Elapsed);
        }

        if (string.IsNullOrWhiteSpace(args.WindowPattern) &&
            string.IsNullOrWhiteSpace(args.ProcessName))
        {
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "FocusWindow requires 'windowPattern' or 'processName'.");
        }

        IntPtr target = IntPtr.Zero;
        if (FindTarget is not null)
        {
            for (var attempt = 1; attempt <= WindowTargets.ResolutionAttempts; attempt++)
            {
                target = FindTarget(args.WindowPattern, args.ProcessName);
                if (target != IntPtr.Zero) break;
                ct.ThrowIfCancellationRequested();
                if (attempt < WindowTargets.ResolutionAttempts)
                    await Windows.Delay(WindowTargets.ResolutionDelay, ct);
            }
        }
        else
        {
            var match = await WindowTargets.ResolveAsync(Windows, args.WindowPattern, args.ProcessName, ct);
            if (match.Kind == WindowMatchKind.OwnWindow)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "JARVIS won't focus its own window.", sw.Elapsed);
            target = match.Found ? match.Handle : IntPtr.Zero;
        }

        if (target == IntPtr.Zero)
        {
            return CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"No window found matching '{args.WindowPattern ?? args.ProcessName}'. " +
                "The application may not be running.");
        }

        try
        {
            (Activate ?? (hwnd => WindowTargets.ActivateWindow(Windows, hwnd)))(target);
            var title = (TitleOf ?? Windows.Title)(target);
            // F10: Windows can refuse a foreground change; report what actually happened.
            if (!(ConfirmForeground ?? Windows.IsForeground)(target))
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows did not let me bring {title} to the front.", sw.Elapsed);
            }
            sw.Stop();
            Logger.LogInformation("[CAP-WIN-001] Focused window: '{Title}'", title);
            return CapabilityResult.Success(new { windowTitle = title }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-001] Failed to focus window");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    internal static bool IsHostedContentWindow(string className) =>
        className.Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal);

    internal static bool MatchesProcess(string? owner, string requested, Func<IReadOnlyList<string>> frameContent) =>
        WindowTargets.MatchesProcess(owner, requested, frameContent);

    /// <summary>
    /// True when the window belongs to the named process, including a packaged app's frame. Every window
    /// command uses this, so "calc.exe" finds the same window whether it is focused, minimized or closed.
    /// </summary>
    internal static bool BelongsTo(IntPtr window, string processName) =>
        WindowTargets.BelongsTo(WindowSurface.Real, window, processName);

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.FocusWindow,
        Version          = SemanticVersion.V1,
        DisplayName      = "Focus Window",
        Description      = "Brings a running application window to the foreground (windowPattern), or cycles windows (cycle: next | previous).",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "WIN.Focus",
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

public sealed record FocusWindowArgs
{
    public string? WindowPattern { get; init; }
    public string? ProcessName   { get; init; }

    /// <summary>"next" (cycle through all open windows) or "previous" (last used window, like Alt+Tab).</summary>
    [AllowedText("next", "previous")]
    public string? Cycle { get; init; }
}

