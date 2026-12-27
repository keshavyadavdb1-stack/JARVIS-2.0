using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-UI-003 — ClickUiElement
/// Clicks a named UI control using UIA InvokePattern. Falls back to a physical
/// mouse click at the element's clickable point when InvokePattern is unavailable.
///
/// Risk: Medium — a button can send, buy or delete, and its label does not say which. Every click
///   is confirmed on its own, and only the control named in that confirmation is clicked.
/// Idempotent: No — clicking a button twice may have different effects.
///
/// Argument contract:
///   { "windowTitle":   string? }  — Optional window title filter
///   { "name":          string? }  — Element name / label (required unless automationId given)
///   { "automationId":  string? }  — AutomationId (required unless name given)
///   { "controlType":   string? }  — "button", "menuitem", etc. (optional, narrows search)
/// </summary>
public sealed class ClickUiElementHandler : CapabilityHandlerBase<ClickUiElementArgs>
{
    public ClickUiElementHandler(ILogger<ClickUiElementHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(ClickUiElementArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.Name) && string.IsNullOrWhiteSpace(args.AutomationId))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "ClickUiElement requires 'name' or 'automationId'.");

        if (UiClickApprovals.Take(args) is not { } approved)
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                "No control was confirmed for this click, so nothing was clicked.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));

        AutomationElement? element;
        try
        {
            element = await UiAutomationHelper.FindElementAsync(
                args.WindowTitle, args.Name, args.AutomationId, args.ControlType,
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                "Element search timed out. The target application may be unresponsive.", sw.Elapsed);
        }

        if (element is null)
        {
            sw.Stop();
            var where = string.IsNullOrWhiteSpace(args.WindowTitle) ? "any window" : $"'{args.WindowTitle}'";
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"UI element '{args.Name ?? args.AutomationId}' not found in {where}.", sw.Elapsed);
        }

        // Check enabled state
        bool isEnabled;
        string elementName;
        UiClickTarget target;
        try
        {
            isEnabled = element.Current.IsEnabled;
            elementName = element.Current.Name;
            target = UiClickTarget.From(element);
        }
        catch (ElementNotAvailableException)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "UI element became unavailable before it could be clicked.", sw.Elapsed);
        }

        if (target.Refusal is { } refusal)
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized, refusal, sw.Elapsed);
        if (target != approved)
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                "The control changed after you approved the click, so nothing was clicked. Please ask again.", sw.Elapsed);

        if (!isEnabled)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"UI element '{elementName}' is disabled and cannot be clicked.", sw.Elapsed);
        }

        // ── Attempt 1: InvokePattern (logical invoke — works even if off-screen) ──
        try
        {
            await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var ip))
                {
                    ((InvokePattern)ip).Invoke();
                    return;
                }

                // ── Attempt 2: Toggle/SelectionItem for checkboxes/radio buttons ──
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var tp))
                {
                    ((TogglePattern)tp).Toggle();
                    return;
                }

                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var si))
                {
                    ((SelectionItemPattern)si).Select();
                    return;
                }

                // ── Attempt 3: Physical mouse click at clickable point ──────────
                UiPointClick.Click(element);
            }, ct).ConfigureAwait(false);

            sw.Stop();
            Logger.LogInformation("[CAP-UI-003] Clicked UI element '{Name}'", elementName);
            return CapabilityResult.Success(
                new { clicked = true, elementName, automationId = element.Current.AutomationId },
                sw.Elapsed);
        }
        catch (ElementNotAvailableException ex)
        {
            sw.Stop();
            return CapabilityResult.Indeterminate(
                $"Element became unavailable during click — cannot confirm if click completed. {ex.Message}",
                sw.Elapsed);
        }
        catch (InvalidOperationException ex)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                $"Element does not support any click pattern: {ex.Message}", sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-UI-003] Failed to click UI element '{Name}'", args.Name);
            return CapabilityResult.Indeterminate(
                $"Click failed with exception — outcome unknown. {ex.Message}", sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.ClickUiElement,
        Version             = SemanticVersion.V1,
        DisplayName         = "Click UI Element",
        Description         = "Clicks a named UI control using UIA InvokePattern or physical mouse fallback.",
        CategoryCode        = "UI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Medium,
        ConfirmEachUse      = true,
        PermissionScope     = "UI.Interact",
        IdempotencyClass    = IdempotencyClass.NonIdempotent,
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

public sealed record ClickUiElementArgs
{
    public string? WindowTitle  { get; init; }
    public string? Name         { get; init; }
    public string? AutomationId { get; init; }
    public string? ControlType  { get; init; }
}
