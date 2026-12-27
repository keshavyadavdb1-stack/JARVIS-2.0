using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-005 — ScrollMouse
/// Scrolls the mouse wheel vertically or horizontally.
/// 
/// Risk: Low (scrolling has minimal side effects).
/// Idempotent: No (repeated scrolling scrolls further).
/// 
/// Argument contract:
///   { "amount": int }            — Scroll amount in wheel delta units (120 = 1 notch)
///                                   Positive = up/left, Negative = down/right
///   { "direction": string? }     — "vertical" (default) or "horizontal"
///   { "lines": int? }            — Alternative: scroll by line count (1 line ≈ 3 notches)
/// </summary>
public sealed class ScrollMouseHandler : CapabilityHandlerBase<ScrollMouseArgs>
{
    private const int WHEEL_DELTA = 120; // Standard wheel delta per notch

    public ScrollMouseHandler(ILogger<ScrollMouseHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(ScrollMouseArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            int scrollAmount;
            
            if (args.Lines.HasValue)
            {
                // Convert lines to wheel delta (3 notches per line)
                scrollAmount = args.Lines.Value * WHEEL_DELTA * 3;
            }
            else if (args.Amount.HasValue)
            {
                scrollAmount = args.Amount.Value;
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "ScrollMouse requires either 'amount' or 'lines'."));
            }

            var direction = args.Direction?.ToLowerInvariant();
            bool horizontal = direction == "horizontal";

            bool success = InputSimulation.SendMouseScroll(scrollAmount, horizontal);

            sw.Stop();

            if (!success)
            {
                Logger.LogWarning("[CAP-INPUT-005] Failed to scroll mouse (UIPI block?)");
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InsufficientPrivilege,
                    "Failed to scroll mouse (UIPI block - elevation required)",
                    sw.Elapsed));
            }

            var scrollDirection = scrollAmount > 0 ? "up/left" : "down/right";
            var axis = horizontal ? "horizontal" : "vertical";
            
            Logger.LogInformation("[CAP-INPUT-005] Scrolled {Direction} ({Axis}) by {Amount} delta",
                scrollDirection, axis, Math.Abs(scrollAmount));

            return Task.FromResult(CapabilityResult.Success(
                new { 
                    amount = scrollAmount, 
                    direction = axis,
                    notches = Math.Abs(scrollAmount) / WHEEL_DELTA 
                }, 
                sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-005] Failed to scroll mouse");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ScrollMouse,
        Version          = SemanticVersion.V1,
        DisplayName      = "Scroll Mouse",
        Description      = "Scrolls the mouse wheel vertically or horizontally.",
        CategoryCode     = "INPUT",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "INPUT.Send",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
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

public sealed record ScrollMouseArgs
{
    public int? Amount { get; init; }
    public int? Lines { get; init; }
    [AllowedText("vertical", "horizontal")]
    public string? Direction { get; init; }
}
