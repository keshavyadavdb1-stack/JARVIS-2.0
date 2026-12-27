using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-007 — CloseWindow
/// Gracefully closes a running application window using WM_CLOSE message.
/// Unlike TerminateProcess, this allows the application to prompt for save or cancel.
///
/// Risk: Medium (can close unsaved work, but app can prompt). Idempotent: no.
///
/// Argument contract:
///   { "windowPattern": string }   — partial title match (case-insensitive)
///   { "processName": string? }    — process name filter (optional, e.g. "notepad")
/// </summary>
public sealed class CloseWindowHandler : CapabilityHandlerBase<CloseWindowArgs>
{
    public CloseWindowHandler(ILogger<CloseWindowHandler> logger) : base(logger) { }

    internal WindowSurface Windows { get; init; } = WindowSurface.Real;
    internal int ClosePollAttempts { get; init; } = 20;
    internal TimeSpan ClosePollDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    protected override async Task<CapabilityResult> ExecuteAsync(CloseWindowArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (args.Foreground != true && string.IsNullOrWhiteSpace(args.WindowPattern) &&
            string.IsNullOrWhiteSpace(args.ProcessName))
        {
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "CloseWindow requires 'windowPattern' or 'processName'.");
        }

        Logger.LogDebug("[CAP-WIN-007] Searching for window: pattern='{Pattern}', process='{Process}'",
            args.WindowPattern, args.ProcessName);

        WindowMatch match;
        if (args.Foreground == true)
        {
            match = WindowTargets.ResolveForeground(Windows);
            if (match.Kind == WindowMatchKind.OwnWindow)
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "JARVIS won't close its own window.", sw.Elapsed);
            }
            if (!match.Found || !Windows.IsVisible(match.Handle))
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    "There is no active window to close.", sw.Elapsed);
            }
        }
        else
        {
            match = await WindowTargets.ResolveAsync(Windows, args.WindowPattern, args.ProcessName, ct);
            if (match.Kind == WindowMatchKind.OwnWindow)
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "JARVIS won't close its own window.", sw.Elapsed);
            }
            if (!match.Found)
            {
                sw.Stop();
                Logger.LogWarning("[CAP-WIN-007] No window found matching '{Pattern}' after 3 attempts",
                    args.WindowPattern ?? args.ProcessName);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.NotFound,
                    $"No window found matching '{args.WindowPattern ?? args.ProcessName}' after 3 attempts. " +
                    "The application may not be running or may already be closed.");
            }
        }

        var target = match.Handle;
        var title = Windows.Title(target);
        if (string.IsNullOrWhiteSpace(title)) title = match.Title;

        try
        {
            Logger.LogDebug("[CAP-WIN-007] Found window: hWnd={Handle:X}, title='{Title}'", (long)target, title);

            if (!Windows.IsWindow(target))
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"The window '{title}' is no longer open.", sw.Elapsed);
            }

            // Force window to foreground first for better close reliability
            Windows.SetForeground(target);
            Windows.Sleep(50);

            // Post WM_CLOSE (graceful close — allows app to prompt for save). Posting instead of
            // SendMessage: a synchronous send blocks this command for as long as the app keeps
            // the message (a save prompt, or apps such as Paint that hide and linger).
            if (!Windows.PostClose(target))
            {
                sw.Stop();
                Logger.LogWarning("[CAP-WIN-007] Close request could not be posted for '{Title}'", title);
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows didn't let me ask {title} to close.", sw.Elapsed);
            }

            // Report what actually happened: closed, or still open (usually a save prompt).
            bool closed = false;
            for (var i = 0; i < ClosePollAttempts && !closed; i++)
            {
                await Windows.Delay(ClosePollDelay, ct);
                closed = !Windows.IsWindow(target) || !Windows.IsVisible(target);
            }

            sw.Stop();
            Logger.LogInformation("[CAP-WIN-007] Close request for '{Title}': closed={Closed}", title, closed);
            if (!closed)
            {
                return CapabilityResult.PartialSuccess(
                    $"Asked {title} to close; it is still open (it may be asking to save or it declined).",
                    sw.Elapsed);
            }

            return CapabilityResult.Success(
                new
                {
                    message = $"Closed {title}.",
                    windowTitle = title,
                    closed = true,
                    requestSubmitted = true,
                    state = "closed"
                },
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-007] Failed to close window");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.CloseWindow,
        Version          = SemanticVersion.V1,
        DisplayName      = "Close Window",
        Description      = "Gracefully closes a window, allowing the application to prompt for save.",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "WIN.Manage",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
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

public sealed record CloseWindowArgs
{
    public bool? Foreground { get; init; }
    public string? WindowPattern { get; init; }
    public string? ProcessName   { get; init; }
}
