using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-COMM-002 — SendEmail. Opens the user's mail client via mailto: (no silent SMTP).
/// High risk — confirmation required by policy.
/// </summary>
public sealed class SendEmailHandler : CapabilityHandlerBase<SendEmailArgs>
{
    public SendEmailHandler(ILogger<SendEmailHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(SendEmailArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.To) || !args.To.Contains('@'))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "SendEmail requires a valid 'to' address."));

        var mailto = $"mailto:{Uri.EscapeDataString(args.To)}?subject={Uri.EscapeDataString(args.Subject ?? "")}&body={Uri.EscapeDataString(args.Body ?? "")}";
        try
        {
            var psi = new ProcessStartInfo { FileName = mailto, UseShellExecute = true };
            var process = Process.Start(psi);
            
            // Non-idempotent: if process spawn failed silently or crashed immediately, we cannot confirm
            if (process == null)
            {
                sw.Stop();
                return Task.FromResult(CapabilityResult.Indeterminate(
                    "Mail client launch returned null — cannot confirm if email draft was opened.", sw.Elapsed));
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2) // ERROR_FILE_NOT_FOUND
        {
            // Definitive failure: no mail client installed
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                $"No mail client installed: {ex.Message}", sw.Elapsed));
        }
        catch (Exception ex)
        {
            // Unknown IPC/process spawn error — non-idempotent action, outcome indeterminate
            sw.Stop();
            Logger.LogWarning(ex, "[CAP-COMM-002] SendEmail process spawn failed with unexpected error");
            return Task.FromResult(CapabilityResult.Indeterminate(
                $"Mail client IPC error: {ex.Message} — cannot confirm if draft was opened.", sw.Elapsed));
        }
        sw.Stop();
        return Task.FromResult(CapabilityResult.Success(new { openedMailClient = true, to = args.To }, sw.Elapsed));
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SendEmail,
        Version = SemanticVersion.V1,
        DisplayName = "Send Email",
        Description = "Opens the system mail client with a prefilled message. Never sends SMTP silently.",
        CategoryCode = "COMM",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "COMM.Send",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Hands off to the OS mail client.",
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record SendEmailArgs
{
    public required string To { get; init; }
    public string? Subject { get; init; }
    public string? Body { get; init; }
}
