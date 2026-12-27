using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-009 — CloseAllWindows
/// "close all windows" closes every open app window (it used to only minimize them).
///
/// Closing is graceful (WM_CLOSE, like clicking X): apps with unsaved work ask to save, and the
/// reply lists the windows that are still open. JARVIS's own window, the taskbar and the desktop
/// are never touched. Minimized windows are closed too.
///
/// Risk: High — it closes everything the user has open, so it always asks first (a High-risk
/// grant can be given for the session at most, never permanently).
/// Argument contract: {} (no arguments)
/// </summary>
public sealed class CloseAllWindowsHandler : CapabilityHandlerBase<CloseAllWindowsArgs>
{
    private readonly Func<IReadOnlyList<ShellWindowCommands.AppWindowInfo>> _listWindows;
    private readonly Action<IntPtr> _requestClose;
    private readonly Func<IntPtr, bool> _isStillOpen;
    private readonly TimeSpan _waitForClose;

    public CloseAllWindowsHandler(ILogger<CloseAllWindowsHandler> logger)
        : this(logger, ShellWindowCommands.ListAppWindows, ShellWindowCommands.RequestClose,
               ShellWindowCommands.IsOpen, TimeSpan.FromSeconds(4)) { }

    internal CloseAllWindowsHandler(ILogger<CloseAllWindowsHandler> logger,
        Func<IReadOnlyList<ShellWindowCommands.AppWindowInfo>> listWindows, Action<IntPtr> requestClose,
        Func<IntPtr, bool> isStillOpen, TimeSpan waitForClose) : base(logger)
    {
        _listWindows = listWindows;
        _requestClose = requestClose;
        _isStillOpen = isStillOpen;
        _waitForClose = waitForClose;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(CloseAllWindowsArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var windows = _listWindows();
        if (windows.Count == 0)
            return CapabilityResult.Success(new { closed = 0, stillOpen = Array.Empty<string>(),
                message = "There are no open windows to close." }, sw.Elapsed);

        foreach (var w in windows)
        {
            try { _requestClose(w.Handle); }
            catch (Exception ex) { Logger.LogWarning(ex, "[CAP-WIN-009] Close request failed for '{Title}'", w.Title); }
        }

        // Wait for the windows to go; the ones left are usually asking to save.
        var remaining = windows.ToList();
        var deadline = sw.Elapsed + _waitForClose;
        while (remaining.Count > 0 && sw.Elapsed < deadline)
        {
            await Task.Delay(150, ct);
            remaining = remaining.Where(w => _isStillOpen(w.Handle)).ToList();
        }

        var closed = windows.Count - remaining.Count;
        var stillOpen = remaining.Select(w => w.Title).ToArray();
        var message = (closed, remaining.Count) switch
        {
            (_, 0) => closed == 1 ? "Closed 1 window." : $"Closed all {closed} windows.",
            (0, _) => $"Asked {remaining.Count} window(s) to close, but they are still open (they may be asking to save): {string.Join(", ", stillOpen)}.",
            _      => $"Closed {closed} of {windows.Count} windows. Still open (may be asking to save): {string.Join(", ", stillOpen)}."
        };
        Logger.LogInformation("[CAP-WIN-009] Close all: {Closed}/{Total} closed; still open: {StillOpen}",
            closed, windows.Count, string.Join(" | ", stillOpen));
        // F18: windows were open and none closed; the request did not achieve anything yet.
        if (closed == 0)
            return CapabilityResult.PartialSuccess(message, sw.Elapsed);
        return CapabilityResult.Success(new { closed, stillOpen, message }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.CloseAllWindows,
        Version             = SemanticVersion.V1,
        DisplayName         = "Close All Windows",
        Description         = "Closes every open app window (like clicking X on each; apps with unsaved work ask to save). " +
                              "Use for 'close all windows' / 'close everything'. To only hide windows use ArrangeWindows minimizeall.",
        CategoryCode        = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.High,
        PermissionScope     = "WIN.CloseAll",
        IdempotencyClass    = IdempotencyClass.NonIdempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(10),
        MaxTimeout          = TimeSpan.FromSeconds(15),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = true,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record CloseAllWindowsArgs;
