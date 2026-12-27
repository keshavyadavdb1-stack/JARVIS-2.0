using System.Diagnostics;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-003 — MoveMouse
/// Moves the mouse cursor to specified screen coordinates.
/// 
/// Coordinates can be absolute (pixels) or relative (percentage of screen).
/// 
/// Risk: Low (moving cursor has minimal side effects).
/// Idempotent: Yes (moving to same position multiple times is safe).
/// 
/// Argument contract:
///   { "x": int, "y": int }               — Absolute pixel coordinates
///   { "xPercent": double, "yPercent": double } — Percentage coordinates (0-100)
/// </summary>
public sealed class MoveMouseHandler : CapabilityHandlerBase<MoveMouseArgs>
{
    public MoveMouseHandler(ILogger<MoveMouseHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(MoveMouseArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            int targetX, targetY;

            // Get screen dimensions
            int screenWidth = GetSystemMetrics(SM_CXSCREEN);
            int screenHeight = GetSystemMetrics(SM_CYSCREEN);

            if (args.XPercent.HasValue && args.YPercent.HasValue)
            {
                // Percentage-based coordinates
                if (args.XPercent < 0 || args.XPercent > 100 || args.YPercent < 0 || args.YPercent > 100)
                {
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.InvalidValue,
                        "Percentage coordinates must be between 0 and 100."));
                }

                targetX = (int)(screenWidth * args.XPercent.Value / 100.0);
                targetY = (int)(screenHeight * args.YPercent.Value / 100.0);
            }
            else if (args.X.HasValue && args.Y.HasValue)
            {
                // Absolute pixel coordinates
                targetX = args.X.Value;
                targetY = args.Y.Value;

                // Validate bounds
                if (targetX < 0 || targetX > screenWidth || targetY < 0 || targetY > screenHeight)
                {
                    Logger.LogWarning("[CAP-INPUT-003] Coordinates ({X}, {Y}) outside screen bounds ({W}x{H})",
                        targetX, targetY, screenWidth, screenHeight);
                }
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "MoveMouse requires either (x, y) or (xPercent, yPercent)."));
            }

            // Convert to absolute coordinates for SendInput (0-65535 range)
            int normalizedX = InputSimulation.NormalizeScreenCoordinate(targetX, screenWidth);
            int normalizedY = InputSimulation.NormalizeScreenCoordinate(targetY, screenHeight);

            bool success = InputSimulation.MoveMouse(normalizedX, normalizedY);

            sw.Stop();

            if (!success)
            {
                Logger.LogWarning("[CAP-INPUT-003] Failed to move mouse (UIPI block?)");
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InsufficientPrivilege,
                    "Failed to move mouse (UIPI block - elevation required)",
                    sw.Elapsed));
            }

            Logger.LogInformation("[CAP-INPUT-003] Moved mouse to ({X}, {Y})", targetX, targetY);

            return Task.FromResult(CapabilityResult.Success(
                new { x = targetX, y = targetY, screenWidth, screenHeight }, 
                sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-003] Failed to move mouse");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    // Win32 P/Invoke for screen metrics
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.MoveMouse,
        Version          = SemanticVersion.V1,
        DisplayName      = "Move Mouse",
        Description      = "Moves the mouse cursor to specified screen coordinates.",
        CategoryCode     = "INPUT",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "INPUT.Send",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(2),
        MaxTimeout       = TimeSpan.FromSeconds(5),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous Win32 call - completes instantly.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Experimental
    };
}

public sealed record MoveMouseArgs
{
    public int? X { get; init; }
    public int? Y { get; init; }
    public double? XPercent { get; init; }
    public double? YPercent { get; init; }
}
