using System.Runtime.InteropServices;
using System.Windows;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-PROD-001 — CaptureClipboardNote via IMemoryWrite.</summary>
public sealed class CaptureClipboardNoteHandler : CapabilityHandlerBase<CaptureClipboardNoteArgs>
{
    private readonly IMemoryWrite _write;
    private readonly Func<CancellationToken, Task<string?>> _readClipboard;

    public CaptureClipboardNoteHandler(IMemoryWrite write, ILogger<CaptureClipboardNoteHandler> logger)
        : this(write, logger, ReadWindowsClipboardAsync) { }

    internal CaptureClipboardNoteHandler(IMemoryWrite write, ILogger<CaptureClipboardNoteHandler> logger,
        Func<CancellationToken, Task<string?>> readClipboard) : base(logger)
    {
        _write = write;
        _readClipboard = readClipboard;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(CaptureClipboardNoteArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var text = args.Text;
        if (text is null)
        {
            try
            {
                text = await _readClipboard(ct);
            }
            catch (ExternalException)
            {
                return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                    "Could not read the Windows clipboard. Try again when it is available.");
            }
            catch (InvalidOperationException)
            {
                return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                    "The Windows clipboard is unavailable in this session.");
            }
        }

        if (string.IsNullOrWhiteSpace(text))
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound, "Clipboard is empty.");

        var result = await _write.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.WorkingMemory,
            Content = text,
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "user:clipboard",
            CorrelationId = CorrelationId.New()
        }, ct);
        sw.Stop();
        return result.Committed
            ? CapabilityResult.Success(new { saved = true, chars = text.Length }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, result.FailureDetail ?? "write failed", sw.Elapsed);
    }

    private static async Task<string?> ReadWindowsClipboardAsync(CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("The clipboard requires the desktop dispatcher.");
        return await dispatcher.InvokeAsync(() => Clipboard.GetText(TextDataFormat.UnicodeText),
            System.Windows.Threading.DispatcherPriority.Normal, ct);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CaptureClipboardNote,
        Version = SemanticVersion.V1,
        DisplayName = "Capture Clipboard Note",
        Description = "Saves clipboard text (or supplied text) as a note.",
        CategoryCode = "PROD",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "PROD.Clipboard",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.DeleteMemory,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CaptureClipboardNoteArgs
{
    public string? Text { get; init; }
}
