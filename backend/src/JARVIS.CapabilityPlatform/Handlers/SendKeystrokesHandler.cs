using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-001 — SendKeystrokes
/// Sends individual keystroke sequences (e.g., pressing Enter, arrow keys, function keys).
/// 
/// For typing text, use CAP-INPUT-006 (TypeText) instead.
/// For shortcuts, use CAP-INPUT-002 (SendKeyboardShortcut) instead.
/// 
/// Risk: Medium (keyboard input can trigger system/application actions).
/// Idempotent: No (repeated execution triggers actions multiple times).
/// 
/// Argument contract:
///   { "keys": string[] }         — Array of key names or VK codes (e.g., ["Enter", "Tab", "F5"])
///   { "delayMs": int? }          — Optional delay between keys (default: 50ms)
/// </summary>
public sealed class SendKeystrokesHandler : CapabilityHandlerBase<SendKeystrokesArgs>
{
    public SendKeystrokesHandler(ILogger<SendKeystrokesHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(SendKeystrokesArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (args.Keys == null || args.Keys.Length == 0)
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "SendKeystrokes requires 'keys' array.");

        var delayMs = args.DelayMs ?? 50;
        if (delayMs < 0 || delayMs > 5000)
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "DelayMs must be between 0 and 5000.");

        try
        {
            var sentCount = 0;
            var failedKeys = new List<string>();

            foreach (var keyName in args.Keys)
            {
                ct.ThrowIfCancellationRequested();

                var vkCode = ParseKey(keyName);
                if (vkCode == 0)
                {
                    failedKeys.Add($"{keyName} (invalid)");
                    continue;
                }

                bool success = InputSimulation.SendKeyPress(vkCode);
                if (!success)
                {
                    failedKeys.Add($"{keyName} (UIPI)");
                }
                else
                {
                    sentCount++;
                }

                // Delay between keys
                if (delayMs > 0 && sentCount < args.Keys.Length)
                {
                    await Task.Delay(delayMs, ct);
                }
            }

            sw.Stop();

            // F13: nothing was typed at all; that is a failure, not a partial success.
            if (sentCount == 0)
                return CapabilityResult.Failure(CapabilityFailureCause.DeviceUnavailable,
                    $"No keys were sent. Failed: {string.Join(", ", failedKeys)}", sw.Elapsed);

            if (failedKeys.Any())
            {
                Logger.LogWarning("[CAP-INPUT-001] Sent {Sent}/{Total} keys, failed: {Failed}",
                    sentCount, args.Keys.Length, string.Join(", ", failedKeys));
                
                return CapabilityResult.PartialSuccess(
                    $"Sent {sentCount}/{args.Keys.Length} keys. Failed: {string.Join(", ", failedKeys)}",
                    sw.Elapsed);
            }

            Logger.LogInformation("[CAP-INPUT-001] Sent {Count} keystroke(s): {Keys}",
                sentCount, string.Join(", ", args.Keys));

            return CapabilityResult.Success(
                new { keysSent = sentCount, keys = args.Keys }, 
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Logger.LogInformation("[CAP-INPUT-001] Keystrokes cancelled");
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-001] Failed to send keystrokes");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private ushort ParseKey(string key)
    {
        var lowerKey = key.ToLowerInvariant();
        
        // Try parsing as hex VK code (e.g., "0x0D")
        if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ushort.TryParse(key[2..], System.Globalization.NumberStyles.HexNumber, null, out ushort vk))
                return vk;
        }

        // Named keys
        return lowerKey switch
        {
            "enter" or "return" => VirtualKeyCodes.VK_RETURN,
            "esc" or "escape" => VirtualKeyCodes.VK_ESCAPE,
            "space" or "spacebar" => VirtualKeyCodes.VK_SPACE,
            "backspace" or "back" => VirtualKeyCodes.VK_BACK,
            "tab" => VirtualKeyCodes.VK_TAB,
            "delete" or "del" => VirtualKeyCodes.VK_DELETE,
            "insert" or "ins" => VirtualKeyCodes.VK_INSERT,
            "home" => VirtualKeyCodes.VK_HOME,
            "end" => VirtualKeyCodes.VK_END,
            "pageup" or "pgup" => VirtualKeyCodes.VK_PRIOR,
            "pagedown" or "pgdn" => VirtualKeyCodes.VK_NEXT,
            "left" => VirtualKeyCodes.VK_LEFT,
            "up" => VirtualKeyCodes.VK_UP,
            "right" => VirtualKeyCodes.VK_RIGHT,
            "down" => VirtualKeyCodes.VK_DOWN,
            "f1" => VirtualKeyCodes.VK_F1,
            "f2" => VirtualKeyCodes.VK_F2,
            "f3" => VirtualKeyCodes.VK_F3,
            "f4" => VirtualKeyCodes.VK_F4,
            "f5" => VirtualKeyCodes.VK_F5,
            "f6" => VirtualKeyCodes.VK_F6,
            "f7" => VirtualKeyCodes.VK_F7,
            "f8" => VirtualKeyCodes.VK_F8,
            "f9" => VirtualKeyCodes.VK_F9,
            "f10" => VirtualKeyCodes.VK_F10,
            "f11" => VirtualKeyCodes.VK_F11,
            "f12" => VirtualKeyCodes.VK_F12,
            _ => ParseAlphanumeric(key)
        };
    }

    private ushort ParseAlphanumeric(string key)
    {
        if (key.Length == 1)
        {
            char ch = char.ToUpperInvariant(key[0]);
            
            // A-Z
            if (ch >= 'A' && ch <= 'Z')
                return (ushort)ch;
            
            // 0-9
            if (ch >= '0' && ch <= '9')
                return (ushort)ch;
        }
        
        return 0;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SendKeystrokes,
        Version          = SemanticVersion.V1,
        DisplayName      = "Send Keystrokes",
        Description      = "Sends individual keystroke sequences (Enter, arrow keys, function keys, etc.).",
        CategoryCode     = "INPUT",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Medium,
        PermissionScope  = "INPUT.Send",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(30),
        MaxTimeout       = TimeSpan.FromMinutes(2),
        SupportsCancellation         = true,
        CancellationUnsupportedReason= null,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Experimental
    };
}

public sealed record SendKeystrokesArgs
{
    public required string[] Keys { get; init; }
    public int? DelayMs { get; init; }
}
