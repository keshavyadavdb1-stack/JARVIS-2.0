using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-002 — SendKeyboardShortcut
/// Sends keyboard shortcuts (e.g., Ctrl+C, Win+D, Alt+F4).
/// 
/// Supports combinations of modifiers (Ctrl, Shift, Alt, Win) with key codes.
/// 
/// Risk: Medium (keyboard shortcuts can trigger system/application actions).
/// Idempotent: No (repeated execution triggers action multiple times).
/// 
/// UIPI Note: Cannot send shortcuts to higher-privilege windows.
/// 
/// Argument contract:
///   { "shortcut": string }       — Human-readable shortcut (e.g., "Ctrl+C", "Win+D")
///   { "modifiers": string[]? }   — Explicit modifiers (e.g., ["Ctrl", "Shift"])
///   { "key": string? }           — Explicit key name or VK code
/// </summary>
public sealed class SendKeyboardShortcutHandler : CapabilityHandlerBase<SendKeyboardShortcutArgs>
{
    // Shortcut alias table
    private static readonly Dictionary<string, (ushort[] modifiers, ushort key)> _shortcuts = 
        new(StringComparer.OrdinalIgnoreCase)
    {
        // Common shortcuts
        ["copy"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_C),
        ["paste"]      = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_V),
        ["cut"]        = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_X),
        ["undo"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_Z),
        ["redo"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_Y),
        ["select all"] = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_A),
        ["save"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_S),
        ["find"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_F),
        ["print"]      = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_P),
        
        // Window management
        ["show desktop"]    = (new[] { VirtualKeyCodes.VK_LWIN }, VirtualKeyCodes.VK_D),
        ["task view"]       = (new[] { VirtualKeyCodes.VK_LWIN }, VirtualKeyCodes.VK_TAB),
        ["close window"]    = (new[] { VirtualKeyCodes.VK_ALT }, VirtualKeyCodes.VK_F4),
        ["switch window"]   = (new[] { VirtualKeyCodes.VK_ALT }, VirtualKeyCodes.VK_TAB),
        ["minimize window"] = (new[] { VirtualKeyCodes.VK_LWIN }, VirtualKeyCodes.VK_DOWN),
        ["maximize window"] = (new[] { VirtualKeyCodes.VK_LWIN }, VirtualKeyCodes.VK_UP),
        
        // System
        ["lock"]            = (new[] { VirtualKeyCodes.VK_LWIN }, (ushort)'L'),
        ["run dialog"]      = (new[] { VirtualKeyCodes.VK_LWIN }, (ushort)'R'),
        ["task manager"]    = (new[] { VirtualKeyCodes.VK_CONTROL, VirtualKeyCodes.VK_SHIFT }, VirtualKeyCodes.VK_ESCAPE),
        ["screenshot"]      = (new[] { VirtualKeyCodes.VK_LWIN, VirtualKeyCodes.VK_SHIFT }, (ushort)'S'),
        
        // Browser
        ["new tab"]         = (new[] { VirtualKeyCodes.VK_CONTROL }, (ushort)'T'),
        ["close tab"]       = (new[] { VirtualKeyCodes.VK_CONTROL }, (ushort)'W'),
        ["reopen tab"]      = (new[] { VirtualKeyCodes.VK_CONTROL, VirtualKeyCodes.VK_SHIFT }, (ushort)'T'),
        ["refresh"]         = (new[] { VirtualKeyCodes.VK_CONTROL }, VirtualKeyCodes.VK_R),
        ["address bar"]     = (new[] { VirtualKeyCodes.VK_CONTROL }, (ushort)'L'),
    };

    public SendKeyboardShortcutHandler(ILogger<SendKeyboardShortcutHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(SendKeyboardShortcutArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            ushort[] modifiers;
            ushort key;

            // Parse shortcut
            if (!string.IsNullOrWhiteSpace(args.Shortcut))
            {
                // Try alias lookup first
                if (_shortcuts.TryGetValue(args.Shortcut, out var shortcut))
                {
                    modifiers = shortcut.modifiers;
                    key = shortcut.key;
                }
                else
                {
                    // Parse string format (e.g., "Ctrl+C", "Win+Shift+S")
                    var parsed = ParseShortcut(args.Shortcut);
                    if (parsed == null)
                    {
                        return CapabilityResult.Failure(
                            CapabilityFailureCause.InvalidValue,
                            $"Invalid shortcut format: '{args.Shortcut}'. Expected format: 'Ctrl+C' or use explicit modifiers/key.");
                    }
                    modifiers = parsed.Value.modifiers;
                    key = parsed.Value.key;
                }
            }
            else if (args.Modifiers != null && args.Key != null)
            {
                // Explicit modifiers + key
                modifiers = args.Modifiers.Select(ParseModifier).Where(m => m != 0).ToArray();
                key = ParseKey(args.Key);
                
                if (key == 0)
                {
                    return CapabilityResult.Failure(
                        CapabilityFailureCause.InvalidValue,
                        $"Invalid key: '{args.Key}'");
                }
            }
            else
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    "SendKeyboardShortcut requires either 'shortcut' or 'modifiers'+'key'.");
            }

            var browserTarget = IntPtr.Zero;
            if (args.BrowserForeground == true)
            {
                browserTarget = InputSimulation.GetForegroundWindow();
                var active = UiAutomationHelper.GetForegroundWindowInfo();
                if (browserTarget == IntPtr.Zero || InputSimulation.GetForegroundWindow() != browserTarget ||
                    active.ProcessName.ToLowerInvariant() is not ("chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi"))
                    return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                        "Bring the browser you want to use to the foreground, then try again.");
            }

            // Press modifiers
            foreach (var modifier in modifiers)
            {
                bool success = InputSimulation.SendKeyDown(modifier);
                if (!success)
                {
                    // Release already-pressed modifiers
                    foreach (var m in modifiers)
                        InputSimulation.SendKeyUp(m);
                    
                    sw.Stop();
                    return CapabilityResult.Failure(
                        CapabilityFailureCause.InsufficientPrivilege,
                        "Failed to send modifier keys (UIPI block - target window requires elevation)",
                        sw.Elapsed);
                }
            }

            bool keySuccess;
            try
            {
                // Give the intended window time to see the modifiers.
                await Task.Delay(10, ct);
                if (browserTarget != IntPtr.Zero && InputSimulation.GetForegroundWindow() != browserTarget)
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                        "The browser lost focus before the shortcut was sent.");
                keySuccess = InputSimulation.SendKeyPress(key);
                await Task.Delay(10, ct);
            }
            finally
            {
                foreach (var modifier in modifiers.Reverse())
                    InputSimulation.SendKeyUp(modifier);
            }

            sw.Stop();

            if (!keySuccess)
            {
                Logger.LogWarning("[CAP-INPUT-002] Failed to send key (UIPI block?)");
                return CapabilityResult.Failure(
                    CapabilityFailureCause.InsufficientPrivilege,
                    "Failed to send key (UIPI block - target window requires elevation)",
                    sw.Elapsed);
            }

            var shortcutDesc = args.Shortcut ?? $"{string.Join("+", args.Modifiers!)}+{args.Key}";
            Logger.LogInformation("[CAP-INPUT-002] Sent keyboard shortcut: {Shortcut}", shortcutDesc);

            return CapabilityResult.Success(
                new { shortcut = shortcutDesc, modifiers = modifiers.Length, key }, 
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Logger.LogInformation("[CAP-INPUT-002] Shortcut cancelled");
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-002] Failed to send keyboard shortcut");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private (ushort[] modifiers, ushort key)? ParseShortcut(string shortcut)
    {
        var parts = shortcut.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;

        var modifiers = new List<ushort>();
        ushort key = 0;

        for (int i = 0; i < parts.Length; i++)
        {
            if (i == parts.Length - 1)
            {
                // Last part is the key
                key = ParseKey(parts[i]);
                if (key == 0) return null;
            }
            else
            {
                // Modifier
                var modifier = ParseModifier(parts[i]);
                if (modifier == 0) return null;
                modifiers.Add(modifier);
            }
        }

        return (modifiers.ToArray(), key);
    }

    private ushort ParseModifier(string modifier)
    {
        return modifier.ToLowerInvariant() switch
        {
            "ctrl" or "control" => VirtualKeyCodes.VK_CONTROL,
            "shift" => VirtualKeyCodes.VK_SHIFT,
            "alt" => VirtualKeyCodes.VK_ALT,
            "win" or "windows" => VirtualKeyCodes.VK_LWIN,
            _ => 0
        };
    }

    private ushort ParseKey(string key)
    {
        // Try special keys
        var lowerKey = key.ToLowerInvariant();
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
        CapabilityId     = CapabilityId.SendKeyboardShortcut,
        Version          = SemanticVersion.V1,
        DisplayName      = "Send Keyboard Shortcut",
        Description      = "Sends keyboard shortcuts (e.g., Ctrl+C, Win+D, Alt+F4).",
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

public sealed record SendKeyboardShortcutArgs
{
    public bool? BrowserForeground { get; init; }
    public string? Shortcut { get; init; }
    public string[]? Modifiers { get; init; }
    public string? Key { get; init; }
}
