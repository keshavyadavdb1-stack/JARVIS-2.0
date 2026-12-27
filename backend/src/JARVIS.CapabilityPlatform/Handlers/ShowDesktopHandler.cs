using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-008 — ShowDesktop
/// Minimizes all windows to show the desktop (Win+D behavior).
///
/// Risk: Low (no data modification, easily reversible). Idempotent: no (toggles).
///
/// Argument contract: (none)
/// </summary>
public sealed class ShowDesktopHandler : CapabilityHandlerBase<ShowDesktopArgs>
{
    public ShowDesktopHandler(ILogger<ShowDesktopHandler> logger) : base(logger) { }

    internal Action MinimizeAll { get; init; } = () => ShellWindowCommands.MinimizeAll();
    internal Func<int> NormalAppWindows { get; init; } = ShellWindowCommands.NormalAppWindowCount;
    internal Action ToggleFallback { get; init; } = ToggleDesktopWithWinD;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal int VerifyAttempts { get; init; } = 5;
    internal TimeSpan VerifyDelay { get; init; } = TimeSpan.FromMilliseconds(50);

    protected override async Task<CapabilityResult> ExecuteAsync(ShowDesktopArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            if (NormalAppWindows() == 0)
            {
                sw.Stop();
                return CapabilityResult.Success(new
                {
                    message = "The desktop is already showing.",
                    alreadySatisfied = true,
                    remaining = 0
                }, sw.Elapsed);
            }

            // Shell MinimizeAll is idempotent; Win+D (fallback) is a toggle that restores every
            // window when the desktop is already shown.
            try
            {
                MinimizeAll();
            }
            catch (Exception shellEx)
            {
                Logger.LogWarning(shellEx, "[CAP-WIN-008] Shell MinimizeAll failed; falling back to Win+D");
                ToggleFallback();
            }

            var remaining = 0;
            for (var attempt = 1; attempt <= VerifyAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                remaining = NormalAppWindows();
                if (remaining == 0) break;
                if (attempt < VerifyAttempts)
                    await Delay(VerifyDelay, ct);
            }

            sw.Stop();
            if (remaining != 0)
            {
                Logger.LogWarning("[CAP-WIN-008] Desktop not shown: {Remaining} window(s) still open", remaining);
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"Windows didn't minimize all windows ({remaining} still open).", sw.Elapsed);
            }

            Logger.LogInformation("[CAP-WIN-008] Show desktop verified");
            return CapabilityResult.Success(new
            {
                message = "Desktop shown (all windows minimized).",
                alreadySatisfied = false,
                remaining = 0
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-008] Failed to show desktop");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private static void ToggleDesktopWithWinD()
    {
        const byte VK_LWIN = 0x5B;
        const byte VK_D = 0x44;
        keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
        keybd_event(VK_D, 0, 0, UIntPtr.Zero);
        keybd_event(VK_D, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    // ── Win32 P/Invoke ────────────────────────────────────────────────────────
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ShowDesktop,
        Version          = SemanticVersion.V1,
        DisplayName      = "Show Desktop",
        Description      = "Minimizes all windows to show the desktop.",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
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

public sealed record ShowDesktopArgs
{
    // No arguments required
}
