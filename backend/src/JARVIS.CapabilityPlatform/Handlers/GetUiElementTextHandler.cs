using System.Diagnostics;
using System.Windows.Automation;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-UI-004 — GetUiElementText
/// Reads the text or value of a UI control.
///
/// Risk: Low — read-only. No side effects.
/// Idempotent: Yes.
///
/// Text extraction order:
///   1. ValuePattern.Current.Value  — text boxes, edit fields, combo boxes
///   2. TextPattern.DocumentRange   — rich text, documents (up to 4096 chars)
///   3. element.Current.Name        — labels, static text, buttons
///
/// Argument contract:
///   { "windowTitle":   string? }  — Optional window title filter
///   { "name":          string? }  — Element name / label
///   { "automationId":  string? }  — AutomationId (exact match)
///   { "controlType":   string? }  — "textbox", "label", etc. (optional)
///
///   At least one of name, automationId, or controlType must be provided.
/// </summary>
public sealed class GetUiElementTextHandler : CapabilityHandlerBase<GetUiElementTextArgs>
{
    public GetUiElementTextHandler(ILogger<GetUiElementTextHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(GetUiElementTextArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.Name) &&
            string.IsNullOrWhiteSpace(args.AutomationId) &&
            string.IsNullOrWhiteSpace(args.ControlType))
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "GetUiElementText requires at least one of: name, automationId, or controlType.");
        }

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
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"UI element '{args.Name ?? args.AutomationId ?? args.ControlType}' not found.", sw.Elapsed);
        }

        try
        {
            var info    = UiAutomationHelper.DescribeElement(element);
            var text    = info.Value;
            var source  = DetermineTextSource(element);

            sw.Stop();
            Logger.LogInformation("[CAP-UI-004] Read text from '{Name}' ({Type}): '{Preview}'",
                info.Name, info.ControlType,
                text.Length <= 60 ? text : text[..60] + "…");

            return CapabilityResult.Success(new
            {
                found        = true,
                elementName  = info.Name,
                automationId = info.AutomationId,
                controlType  = info.ControlType,
                text,
                textSource   = source,
                charCount    = text.Length
            }, sw.Elapsed);
        }
        catch (ElementNotAvailableException ex)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"Element became unavailable: {ex.Message}", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-UI-004] Failed to read UI element text");
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private static string DetermineTextSource(AutomationElement el)
    {
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out _))   return "ValuePattern";
        if (el.TryGetCurrentPattern(TextPattern.Pattern, out _))    return "TextPattern";
        return "Name";
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.GetUiElementText,
        Version             = SemanticVersion.V1,
        DisplayName         = "Get UI Element Text",
        Description         = "Reads the text or value of a UI control using UIA patterns.",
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

public sealed record GetUiElementTextArgs
{
    public string? WindowTitle  { get; init; }
    public string? Name         { get; init; }
    public string? AutomationId { get; init; }
    public string? ControlType  { get; init; }
}
