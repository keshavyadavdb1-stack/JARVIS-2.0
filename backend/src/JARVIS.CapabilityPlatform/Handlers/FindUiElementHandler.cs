using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-UI-002 — FindUiElement
/// Finds UI controls in an application window and returns their details.
///
/// Risk: Low — read-only. Never modifies application state.
/// Idempotent: Yes.
///
/// Search is scoped to the specified window (or all top-level windows if
/// windowTitle is omitted). Returns up to 20 matching elements.
///
/// Argument contract:
///   { "windowTitle":   string? }  — Optional window title filter (partial match OK)
///   { "name":          string? }  — Element name / label to search for
///   { "automationId":  string? }  — AutomationId (exact match)
///   { "controlType":   string? }  — "button", "textbox", "checkbox", etc.
///
///   At least one of name, automationId, or controlType must be provided.
/// </summary>
public sealed class FindUiElementHandler : CapabilityHandlerBase<FindUiElementArgs>
{
    public FindUiElementHandler(ILogger<FindUiElementHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(FindUiElementArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // Need at least one search criterion
        if (string.IsNullOrWhiteSpace(args.Name) &&
            string.IsNullOrWhiteSpace(args.AutomationId) &&
            string.IsNullOrWhiteSpace(args.ControlType))
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "FindUiElement requires at least one of: name, automationId, or controlType.");
        }

        // Apply a hard timeout inside the UIA search, independent of outer cancellation
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            var elements = await UiAutomationHelper.FindAllElementsAsync(
                args.WindowTitle, args.Name, args.AutomationId, args.ControlType,
                timeoutCts.Token).ConfigureAwait(false);

            sw.Stop();
            Logger.LogInformation("[CAP-UI-002] Found {Count} element(s) matching name='{Name}' type='{Type}'",
                elements.Count, args.Name ?? "*", args.ControlType ?? "*");

            return CapabilityResult.Success(new
            {
                found   = elements.Count > 0,
                count   = elements.Count,
                elements = elements.Select(e => new
                {
                    name         = e.Name,
                    automationId = e.AutomationId,
                    controlType  = e.ControlType,
                    className    = e.ClassName,
                    isEnabled    = e.IsEnabled,
                    isOffscreen  = e.IsOffscreen,
                    value        = e.Value
                }).ToList()
            }, sw.Elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                "UI element search timed out (8s). The target application may be unresponsive.", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-UI-002] Failed to find UI element");
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.FindUiElement,
        Version             = SemanticVersion.V1,
        DisplayName         = "Find UI Element",
        Description         = "Finds UI controls in an application window by name, automationId, or type.",
        CategoryCode        = "UI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "UI.Read",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(15),
        MaxTimeout          = TimeSpan.FromSeconds(30),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = true,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record FindUiElementArgs
{
    public string? WindowTitle  { get; init; }
    public string? Name         { get; init; }
    public string? AutomationId { get; init; }
    public string? ControlType  { get; init; }
}
