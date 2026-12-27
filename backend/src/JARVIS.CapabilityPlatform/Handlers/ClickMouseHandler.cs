using System.Diagnostics;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-004 — ClickMouse
/// Clicks the mouse at the current cursor position.
/// 
/// Supports left, right, and middle button clicks, as well as double-click.
/// 
/// Risk: Medium (clicking can trigger UI actions).
/// Idempotent: No (repeated clicks trigger actions multiple times).
/// 
/// Argument contract:
///   { "button": string? }        — Button to click: "left" (default), "right", "middle"
///   { "doubleClick": bool? }     — True for double-click (default: false)
///   { "x": int?, "y": int? }     — Optional: move to coordinates before clicking
/// </summary>
public sealed class ClickMouseHandler : CapabilityHandlerBase<ClickMouseArgs>
{
    public ClickMouseHandler(ILogger<ClickMouseHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(ClickMouseArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            // Parse button
            var button = (args.Button?.ToLowerInvariant()) switch
            {
                "right" => MouseButton.Right,
                "middle" => MouseButton.Middle,
                _ => MouseButton.Left
            };

            // Move mouse first if coordinates provided
            if (args.X.HasValue && args.Y.HasValue)
            {
                // Get screen dimensions using Win32
                int screenWidth = GetSystemMetrics(SM_CXSCREEN);
                int screenHeight = GetSystemMetrics(SM_CYSCREEN);
                
                int normalizedX = InputSimulation.NormalizeScreenCoordinate(args.X.Value, screenWidth);
                int normalizedY = InputSimulation.NormalizeScreenCoordinate(args.Y.Value, screenHeight);
                
                bool moveSuccess = InputSimulation.MoveMouse(normalizedX, normalizedY);
                if (!moveSuccess)
                {
                    sw.Stop();
                    return CapabilityResult.Failure(
                        CapabilityFailureCause.InsufficientPrivilege,
                        "Failed to move mouse before clicking (UIPI block)",
                        sw.Elapsed);
                }
                
                // Brief delay for cursor to settle
                await Task.Delay(50, ct);
            }

            // Perform click
            bool clickSuccess = InputSimulation.SendMouseClick(button);
            
            if (!clickSuccess)
            {
                sw.Stop();
                Logger.LogWarning("[CAP-INPUT-004] Failed to click mouse (UIPI block?)");
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InsufficientPrivilege,
                    "Failed to click mouse (UIPI block - elevation required)",
                    sw.Elapsed);
            }

            // Double-click if requested
            if (args.DoubleClick == true)
            {
                await Task.Delay(50, ct); // Standard double-click interval
                clickSuccess = InputSimulation.SendMouseClick(button);
                
                if (!clickSuccess)
                {
                    sw.Stop();
                    Logger.LogWarning("[CAP-INPUT-004] Failed on second click of double-click");
                    return CapabilityResult.PartialSuccess(
                        "First click succeeded, second click blocked by UIPI",
                        sw.Elapsed);
                }
            }

            sw.Stop();

            var clickType = args.DoubleClick == true ? "double-click" : "click";
            Logger.LogInformation("[CAP-INPUT-004] {Button} {ClickType} executed", button, clickType);

            return CapabilityResult.Success(
                new { button = button.ToString(), doubleClick = args.DoubleClick ?? false }, 
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Logger.LogInformation("[CAP-INPUT-004] Click cancelled");
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-004] Failed to click mouse");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    // Win32 P/Invoke for screen metrics
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    
    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ClickMouse,
        Version          = SemanticVersion.V1,
        DisplayName      = "Click Mouse",
        Description      = "Clicks the mouse at the current cursor position or specified coordinates.",
        CategoryCode     = "INPUT",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "INPUT.Send",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = true,
        CancellationUnsupportedReason= null,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Experimental
    };
}

public sealed record ClickMouseArgs
{
    [AllowedText("left", "right", "middle")]
    public string? Button { get; init; }
    public bool? DoubleClick { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
}
