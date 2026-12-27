using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-INPUT-006 — TypeText
/// Inserts literal Unicode text into the focused editor or sends Unicode keyboard input.
/// 
/// Uses KEYEVENTF_UNICODE to support full Unicode range (emoji, non-Latin scripts, etc.).
/// 
/// Risk: Medium (sends keystrokes to active window — could affect any application).
/// Idempotent: No (repeated execution types text multiple times).
/// 
/// UIPI Note: Cannot type into higher-privilege windows (UAC dialogs, admin apps).
/// 
/// Argument contract:
///   { "text": string }           — The text to type
///   { "delayMs": int? }          — Optional delay between characters (default: 10ms)
/// </summary>
public sealed class TypeTextHandler : CapabilityHandlerBase<TypeTextArgs>
{
    public TypeTextHandler(ILogger<TypeTextHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(TypeTextArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrEmpty(args.Text))
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "TypeText requires 'text' argument.");

        var delayMs = args.DelayMs ?? 10;
        if (delayMs < 0 || delayMs > 1000)
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "DelayMs must be between 0 and 1000.");

        try
        {
            var destination = InputSimulation.GetForegroundWindow();
            var focused = NativeEditInput.FocusedControl(destination);
            if (focused == IntPtr.Zero)
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    "Focus the app that should receive the text, then try again.");

            bool StillFocused() => InputSimulation.GetForegroundWindow() == destination &&
                NativeEditInput.FocusedControl(destination) == focused;

            if (NativeEditInput.IsRichEditDocument(focused))
            {
                if (args.Text.Contains('\0'))
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                        "This editor cannot contain a null character.");

                var edit = NativeEditInput.Insert(focused, args.Text, StillFocused);
                Logger.LogDebug("[CAP-INPUT-006] RichEdit insertion {Result} for {Length} UTF-16 units",
                    edit, args.Text.Length);
                return edit switch
                {
                    NativeEditInput.EditResult.Verified => CapabilityResult.Success(
                        new { text = args.Text, charsSent = args.Text.Length, contentVerified = true }, sw.Elapsed),
                    NativeEditInput.EditResult.FocusChanged => CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                        "Focus changed before I entered the text."),
                    NativeEditInput.EditResult.Denied => CapabilityResult.Failure(CapabilityFailureCause.InsufficientPrivilege,
                        "Windows didn't allow text entry into the focused editor."),
                    _ => CapabilityResult.Indeterminate("Check the document before trying again.", sw.Elapsed)
                };
            }

            var charCount = 0;
            foreach (var ch in args.Text)
            {
                ct.ThrowIfCancellationRequested();

                if (!StillFocused())
                    return charCount == 0
                        ? CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                            "Focus changed before I sent the text.")
                        : CapabilityResult.PartialSuccess("I stopped sending text when focus changed.", sw.Elapsed);

                if (!InputSimulation.SendUnicodeChar(ch))
                    return CapabilityResult.Indeterminate("Windows did not accept all the input events. Check the destination before trying again.", sw.Elapsed);

                charCount++;
                if (delayMs > 0 && charCount < args.Text.Length)
                    await Task.Delay(delayMs, ct);
            }

            Logger.LogDebug("[CAP-INPUT-006] Windows queued {Count} UTF-16 units", charCount);
            return CapabilityResult.Success(
                new { text = args.Text, charsSent = charCount, contentVerified = false },
                sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            Logger.LogInformation("[CAP-INPUT-006] TypeText cancelled after {Elapsed}ms", sw.ElapsedMilliseconds);
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-INPUT-006] Failed to type text");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.TypeText,
        Version          = SemanticVersion.V1,
        DisplayName      = "Type Text",
        Description      = "Inserts literal Unicode text into the focused editor or sends Unicode keyboard input.",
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

public sealed record TypeTextArgs
{
    [System.ComponentModel.DataAnnotations.Required(AllowEmptyStrings = true)] // spaces and line breaks are text too
    public required string Text { get; init; }
    public int? DelayMs { get; init; }
}
