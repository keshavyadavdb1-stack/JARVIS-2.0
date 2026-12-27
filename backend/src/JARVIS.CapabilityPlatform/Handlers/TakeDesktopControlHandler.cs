using System.Diagnostics;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-UI-005 — TakeDesktopControl
/// Composite capability that coordinates existing desktop-control capabilities
/// for safe, sequenced desktop interaction.
///
/// Risk: Medium — coordinates multiple input actions; requires UI permission scope.
/// Idempotent: No (sequence of non-idempotent actions).
///
/// Argument contract:
///   { "targetWindow":   string }  — Window title/pattern to focus (required)
///   { "actions":        array }   — Ordered list of actions to execute
///   { "verifyWindow":   bool? }   — Re-verify window focus between actions (default: true)
///   { "gracePeriodMs":  int? }    — Delay between actions in ms (default: 200)
///   { "authorizationContext": object? } — Optional: preserves caller's authorization context
///                                         (RequestingModuleIdentity, IsAttendedSession, CorrelationId)
///
/// Actions array elements:
///   { "type": "keystrokes", "keys": ["Ctrl", "S"] }
///   { "type": "typeText", "text": "Hello World" }
///   { "type": "clickElement", "name": "Save", "controlType": "button" }
///   { "type": "clickMouse", "x": 100, "y": 200 }
///   { "type": "moveMouse", "x": 100, "y": 200 }
///   { "type": "shortcut", "keys": ["Alt", "F4"] }
/// </summary>
public sealed class TakeDesktopControlHandler : ICapabilityHandler
{
    private readonly IInvokeCapability _capabilities;
    private readonly IAuthorizeExecution _policy;
    private readonly ILogger<TakeDesktopControlHandler> _logger;

    public TakeDesktopControlHandler(
        IInvokeCapability capabilities,
        IAuthorizeExecution policy,
        ILogger<TakeDesktopControlHandler> logger)
    {
        _capabilities = capabilities;
        _policy = policy;
        _logger = logger;
    }

    public async Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var corr = CorrelationId.New();

        try
        {
            var args = CoerceArgs(arguments);
            if (args is null)
            {
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "Arguments could not be resolved to TakeDesktopControlArgs.", sw.Elapsed);
            }

            // Determine authorization context from args or use defaults
            var authContext = args.AuthorizationContext ?? new Dictionary<string, object>();
            var requestingModule = authContext.TryGetValue("requestingModuleIdentity", out var modObj)
                ? modObj?.ToString() ?? ModuleIdentity.CapabilityPlatform
                : ModuleIdentity.CapabilityPlatform;
            var isAttended = authContext.TryGetValue("isAttendedSession", out var attObj)
                && bool.TryParse(attObj?.ToString(), out var attended) && attended;
            var parentCorr = authContext.TryGetValue("correlationId", out var corrObj)
                && Guid.TryParse(corrObj?.ToString(), out var parsedCorr)
                ? new CorrelationId(parsedCorr)
                : corr;

            // Step 1: Focus target window (with authorization)
            var focusResult = await FocusTargetWindowAsync(args.TargetWindow, requestingModule, isAttended, parentCorr, ct);
            if (focusResult.Outcome != CapabilityResultOutcome.Success)
            {
                return focusResult;
            }

            // Step 2: Execute action sequence
            var actionResults = new List<object>();
            string? lastWindowTitle = null;

            foreach (var action in args.Actions)
            {
                ct.ThrowIfCancellationRequested();

                // Re-verify window focus before each action (if enabled)
                if (args.VerifyWindow)
                {
                    var verifyResult = await VerifyWindowFocusAsync(args.TargetWindow, requestingModule, isAttended, parentCorr, ct);
                    if (verifyResult.Outcome != CapabilityResultOutcome.Success)
                    {
                        return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                            $"Target window lost focus during execution: {verifyResult.FailureMessage}", sw.Elapsed);
                    }
                    lastWindowTitle = GetWindowTitleFromResult(verifyResult);
                }

                var actionResult = await ExecuteActionAsync(action, requestingModule, isAttended, parentCorr, ct);
                actionResults.Add(new
                {
                    action.Type,
                    result = actionResult.Outcome.ToString(),
                    actionResult.FailureMessage,
                    actionResult.OutputPayload
                });

                if (actionResult.Outcome == CapabilityResultOutcome.Failure)
                {
                    return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                        $"Action '{action.Type}' failed: {actionResult.FailureMessage}", sw.Elapsed);
                }

                // F13: a step that only partly happened leaves the window in an unknown state for
                // the next step; stop and say so instead of finishing with Success.
                if (actionResult.Outcome == CapabilityResultOutcome.PartialSuccess)
                {
                    return CapabilityResult.PartialSuccess(
                        $"Action '{action.Type}' only partly completed ({actionResult.CompensationRequired ?? actionResult.FailureMessage}); " +
                        $"stopped after {actionResults.Count} of {args.Actions.Count} actions.", sw.Elapsed);
                }

                if (actionResult.Outcome == CapabilityResultOutcome.Indeterminate)
                {
                    return CapabilityResult.Indeterminate(
                        $"Action '{action.Type}' returned indeterminate result. Side effects unknown.",
                        sw.Elapsed);
                }

                // Grace period between actions
                if (args.GracePeriodMs > 0)
                {
                    await Task.Delay(args.GracePeriodMs, ct);
                }
            }

            sw.Stop();
            _logger.LogInformation("[CAP-UI-005] Desktop control sequence completed: {Count} actions on window '{Window}'",
                args.Actions.Count, lastWindowTitle ?? args.TargetWindow);

            return CapabilityResult.Success(new
            {
                windowTitle = lastWindowTitle ?? args.TargetWindow,
                actionsExecuted = args.Actions.Count,
                results = actionResults
            }, sw.Elapsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Execution cancelled.", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "[CAP-UI-005] TakeDesktopControl failed");
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private async Task<CapabilityResult> FocusTargetWindowAsync(string targetWindow, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        _logger.LogDebug("[CAP-UI-005] Focusing window: '{Target}'", targetWindow);

        var focusArgs = new { windowPattern = targetWindow };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.FocusWindow,
            Arguments = focusArgs,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for FocusWindow: {authDecision.Outcome}", TimeSpan.Zero);
        }

        var result = await _capabilities.InvokeAsync(
            CapabilityId.FocusWindow,
            focusArgs,
            authDecision.Token!,
            corr,
            cancellationToken: ct);

        if (result.Outcome == CapabilityResultOutcome.Success)
        {
            _logger.LogDebug("[CAP-UI-005] Window focused successfully");
        }
        else
        {
            _logger.LogWarning("[CAP-UI-005] Failed to focus window: {Msg}", result.FailureMessage);
        }

        return result;
    }

    private async Task<CapabilityResult> VerifyWindowFocusAsync(string expectedWindow, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        _logger.LogDebug("[CAP-UI-005] Verifying window focus: '{Expected}'", expectedWindow);

        var getActiveArgs = new { };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.GetActiveWindowInfo,
            Arguments = getActiveArgs,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for GetActiveWindowInfo: {authDecision.Outcome}", TimeSpan.Zero);
        }

        var result = await _capabilities.InvokeAsync(
            CapabilityId.GetActiveWindowInfo,
            getActiveArgs,
            authDecision.Token!,
            corr,
            cancellationToken: ct);

        if (result.Outcome == CapabilityResultOutcome.Success && result.OutputPayload is not null)
        {
            var payload = result.OutputPayload as JsonElement?;
            if (payload.HasValue)
            {
                var activeTitle = payload.Value.TryGetProperty("Title", out var titleProp)
                    ? titleProp.GetString() ?? ""
                    : "";
                
                if (!string.IsNullOrWhiteSpace(activeTitle) &&
                    activeTitle.Contains(expectedWindow, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug("[CAP-UI-005] Window focus verified: '{Active}'", activeTitle);
                    return CapabilityResult.Success(new { title = activeTitle }, result.ExecutionDuration);
                }

                _logger.LogWarning("[CAP-UI-005] Active window mismatch. Expected: '{Expected}', Got: '{Active}'",
                    expectedWindow, activeTitle);
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"Active window '{activeTitle}' does not match expected '{expectedWindow}'", result.ExecutionDuration);
            }
        }

        return result;
    }

    private async Task<CapabilityResult> ExecuteActionAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        _logger.LogDebug("[CAP-UI-005] Executing action: {Type}", action.Type);

        return action.Type.ToLowerInvariant() switch
        {
            "keystrokes" => await ExecuteKeystrokesAsync(action, requestingModule, isAttended, corr, ct),
            "typetext" => await ExecuteTypeTextAsync(action, requestingModule, isAttended, corr, ct),
            "clickelement" => await ExecuteClickElementAsync(action, requestingModule, isAttended, corr, ct),
            "clickmouse" => await ExecuteClickMouseAsync(action, requestingModule, isAttended, corr, ct),
            "movemouse" => await ExecuteMoveMouseAsync(action, requestingModule, isAttended, corr, ct),
            "shortcut" => await ExecuteShortcutAsync(action, requestingModule, isAttended, corr, ct),
            _ => CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"Unknown action type: {action.Type}. Supported: keystrokes, typeText, clickElement, clickMouse, moveMouse, shortcut")
        };
    }

    private async Task<CapabilityResult> ExecuteKeystrokesAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var keys = action.Parameters?.GetValueOrDefault("keys") as IEnumerable<object>
            ?? throw new ArgumentException("keystrokes action requires 'keys' array");
        
        var keysList = new List<string>();
        foreach (var k in keys) keysList.Add(k?.ToString() ?? "");
        
        var args = new { keys = keysList.ToArray() };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.SendKeystrokes,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for SendKeystrokes: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.SendKeystrokes,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private async Task<CapabilityResult> ExecuteTypeTextAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var text = action.Parameters?.GetValueOrDefault("text") as string
            ?? throw new ArgumentException("typeText action requires 'text' string");
        
        var args = new { text };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.TypeText,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for TypeText: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.TypeText,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private async Task<CapabilityResult> ExecuteClickElementAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var name = action.Parameters?.GetValueOrDefault("name") as string
            ?? throw new ArgumentException("clickElement action requires 'name'");
        
        object args;
        if (action.Parameters?.TryGetValue("controlType", out var ctrlType) == true && ctrlType is string)
        {
            args = new { name, controlType = ctrlType };
        }
        else
        {
            args = new { name };
        }
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.ClickUiElement,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for ClickUiElement: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.ClickUiElement,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private async Task<CapabilityResult> ExecuteClickMouseAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var parameters = action.Parameters ?? new Dictionary<string, object>();
        if (!parameters.TryGetValue("x", out var xObj) || !parameters.TryGetValue("y", out var yObj))
        {
            throw new ArgumentException("clickMouse action requires 'x' and 'y' coordinates");
        }
        
        var args = new { x = Convert.ToInt32(xObj), y = Convert.ToInt32(yObj) };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.ClickMouse,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for ClickMouse: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.ClickMouse,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private async Task<CapabilityResult> ExecuteMoveMouseAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var parameters = action.Parameters ?? new Dictionary<string, object>();
        if (!parameters.TryGetValue("x", out var xObj) || !parameters.TryGetValue("y", out var yObj))
        {
            throw new ArgumentException("moveMouse action requires 'x' and 'y' coordinates");
        }
        
        var args = new { x = Convert.ToInt32(xObj), y = Convert.ToInt32(yObj) };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.MoveMouse,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for MoveMouse: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.MoveMouse,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private async Task<CapabilityResult> ExecuteShortcutAsync(DesktopAction action, string requestingModule, bool isAttended, CorrelationId corr, CancellationToken ct)
    {
        var keys = action.Parameters?.GetValueOrDefault("keys") as IEnumerable<object>
            ?? throw new ArgumentException("shortcut action requires 'keys' array");
        
        var keysList = new List<string>();
        foreach (var k in keys) keysList.Add(k?.ToString() ?? "");
        
        var args = new { keys = keysList.ToArray() };
        var authReq = new AuthorizationRequest
        {
            CapabilityId = CapabilityId.SendKeyboardShortcut,
            Arguments = args,
            RequestingModuleIdentity = requestingModule,
            CorrelationId = corr,
            IsAttendedSession = isAttended
        };
        var authDecision = _policy.Authorize(authReq);
        if (authDecision.Outcome != AuthorizationOutcome.Authorized)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                $"Authorization denied for SendKeyboardShortcut: {authDecision.Outcome}", TimeSpan.Zero);
        }

        return await _capabilities.InvokeAsync(
            CapabilityId.SendKeyboardShortcut,
            args,
            authDecision.Token!,
            corr,
            cancellationToken: ct);
    }

    private static TakeDesktopControlArgs? CoerceArgs(object raw)
    {
        if (raw is TakeDesktopControlArgs typed) return typed;

        if (raw is IReadOnlyDictionary<string, object> dict ||
            raw is Dictionary<string, object>)
        {
            var json = JsonSerializer.Serialize(raw);
            return JsonSerializer.Deserialize<TakeDesktopControlArgs>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        if (raw is JsonElement elem)
        {
            return elem.Deserialize<TakeDesktopControlArgs>(
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        var fallback = JsonSerializer.Serialize(raw);
        return JsonSerializer.Deserialize<TakeDesktopControlArgs>(fallback,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }

    private static string? GetWindowTitleFromResult(CapabilityResult result)
    {
        if (result.OutputPayload is JsonElement payload)
        {
            if (payload.TryGetProperty("title", out var titleProp))
                return titleProp.GetString();
        }
        return null;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.TakeDesktopControl,
        Version             = SemanticVersion.V1,
        DisplayName         = "Take Desktop Control",
        Description         = "Coordinates window focus, input, and UI automation for composite desktop interactions.",
        CategoryCode        = "UI",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Medium,
        PermissionScope     = "UI.Write",
        IdempotencyClass    = IdempotencyClass.NonIdempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(30),
        MaxTimeout          = TimeSpan.FromSeconds(60),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = true,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record TakeDesktopControlArgs
{
    public string TargetWindow { get; init; } = "";
    public List<DesktopAction> Actions { get; init; } = new();
    public bool VerifyWindow { get; init; } = true;
    public int GracePeriodMs { get; init; } = 200;
    public Dictionary<string, object>? AuthorizationContext { get; init; }
}

public sealed record DesktopAction
{
    public string Type { get; init; } = "";
    public Dictionary<string, object>? Parameters { get; init; }
}