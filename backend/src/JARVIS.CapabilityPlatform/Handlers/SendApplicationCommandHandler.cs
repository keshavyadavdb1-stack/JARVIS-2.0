using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using System.Windows.Automation;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-APP-002 — SendApplicationCommand
/// Sends automation commands to applications via UI Automation API.
///
/// Risk: Medium (non-idempotent, affects application state).
/// Idempotent: no (invoking the same control twice may have different effects).
///
/// Argument contract:
///   { 
///     "applicationIdentifier": string,  — window title or process name
///     "command": string,                — command to invoke (e.g., 'File.Open', 'Edit.Copy')
///     "parameters": Dictionary<string, object>? — optional command parameters
///   }
///
/// <b>Current Implementation Limitations:</b>
/// This is a basic initial implementation that supports:
/// - Simple menu/button invokes via InvokePattern only
/// - Basic navigation of automation tree by menu path (e.g., 'File.Open')
/// - Standard Windows controls that implement InvokePattern
///
/// <b>Not Currently Supported:</b>
/// - Complex custom controls without InvokePattern
/// - Application-specific command libraries or macros
/// - Rich UI interactions beyond simple invokes (drag/drop, gestures, etc.)
/// - Context-aware command resolution
///
/// Future enhancements will add plugin-based command mappings for specific applications
/// and support for additional automation patterns beyond InvokePattern.
/// </summary>
public sealed class SendApplicationCommandHandler : CapabilityHandlerBase<SendApplicationCommandArgs>
{
    public SendApplicationCommandHandler(ILogger<SendApplicationCommandHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(SendApplicationCommandArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (string.IsNullOrWhiteSpace(args.ApplicationIdentifier))
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "SendApplicationCommand requires 'applicationIdentifier' parameter.");
            }

            if (string.IsNullOrWhiteSpace(args.Command))
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "SendApplicationCommand requires 'command' parameter.");
            }

            // Step 1: Find target application window using non-blocking helper
            var root = AutomationElement.RootElement;
            var targetWindow = UiAutomationHelper.FindWindowByTitle(root, args.ApplicationIdentifier);

            if (targetWindow == null)
            {
                sw.Stop();
                Logger.LogWarning("[CAP-APP-002] Application window not found: {AppId}", args.ApplicationIdentifier);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Application not found: {args.ApplicationIdentifier}");
            }

            Logger.LogDebug("[CAP-APP-002] Found target window: {WindowName}", targetWindow.Current.Name);

            // Step 2: Parse command to determine control path
            var commandParts = args.Command.Split('.');
            
            // Step 3: Navigate automation tree to target control using non-blocking helper
            var currentElement = await UiAutomationHelper.FindElementByPathAsync(
                targetWindow, commandParts, ct).ConfigureAwait(false);

            if (currentElement == null)
            {
                sw.Stop();
                Logger.LogWarning("[CAP-APP-002] Control not found in path: {Command}", args.Command);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Control not found: {args.Command}");
            }

            // Step 4: Get InvokePattern from control and invoke
            try
            {
                if (currentElement.TryGetCurrentPattern(InvokePattern.Pattern, out object? pattern))
                {
                    var invokePattern = (InvokePattern)pattern;
                    invokePattern.Invoke();
                    
                    sw.Stop();
                    Logger.LogInformation("[CAP-APP-002] Successfully invoked command '{Command}' on '{App}'",
                        args.Command, args.ApplicationIdentifier);
                    
                    return CapabilityResult.Success(
                        new
                        {
                            applicationIdentifier = args.ApplicationIdentifier,
                            command = args.Command,
                            invoked = true
                        },
                        sw.Elapsed);
                }
                else
                {
                    sw.Stop();
                    Logger.LogWarning("[CAP-APP-002] Control does not support InvokePattern: {Command}", args.Command);
                    return CapabilityResult.Failure(
                        CapabilityFailureCause.Unsupported,
                        $"Control does not support invocation: {args.Command}");
                }
            }
            catch (ElementNotEnabledException ex)
            {
                sw.Stop();
                Logger.LogWarning(ex, "[CAP-APP-002] Control is disabled: {Command}", args.Command);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Control is disabled: {args.Command}");
            }
        }
        catch (ElementNotAvailableException ex)
        {
            // Non-idempotent: UI Automation element disappeared mid-operation
            // Cannot confirm if the invoke completed before the element became unavailable
            sw.Stop();
            Logger.LogWarning(ex, "[CAP-APP-002] Automation element became unavailable during operation");
            return CapabilityResult.Indeterminate(
                $"Control became unavailable during invocation: {ex.Message} — cannot confirm if command executed.", sw.Elapsed);
        }
        catch (InvalidOperationException ex)
        {
            // Definitive failure: operation not supported
            sw.Stop();
            Logger.LogError(ex, "[CAP-APP-002] Invalid automation operation");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unsupported,
                $"Unsupported operation: {ex.Message}", sw.Elapsed);
        }
        catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x80004005)) // E_FAIL
        {
            // Non-idempotent: IPC/COM failure mid-invocation
            sw.Stop();
            Logger.LogWarning(ex, "[CAP-APP-002] UI Automation IPC failure");
            return CapabilityResult.Indeterminate(
                $"UI Automation IPC error: {ex.Message} — cannot confirm command execution.", sw.Elapsed);
        }
        catch (Exception ex)
        {
            // Unknown exception: treat as indeterminate for non-idempotent command
            sw.Stop();
            Logger.LogError(ex, "[CAP-APP-002] Failed to send application command");
            return CapabilityResult.Indeterminate(
                $"Application command error: {ex.Message} — outcome cannot be confirmed.", sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SendApplicationCommand,
        Version          = SemanticVersion.V1,
        DisplayName      = "Send Application Command",
        Description      = "Sends automation commands to applications via UI Automation",
        CategoryCode     = "APP",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "APP.Control",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(10),
        SupportsCancellation         = true,
        CancellationUnsupportedReason= null,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SendApplicationCommandArgs
{
    /// <summary>
    /// Window title or process name to identify the target application.
    /// </summary>
    public string ApplicationIdentifier { get; init; } = string.Empty;

    /// <summary>
    /// Command to invoke (e.g., 'File.Open', 'Edit.Copy').
    /// Format: dot-separated path through UI element hierarchy.
    /// </summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>
    /// Optional command parameters (not currently used in basic implementation).
    /// </summary>
    public Dictionary<string, object>? Parameters { get; init; }
}
