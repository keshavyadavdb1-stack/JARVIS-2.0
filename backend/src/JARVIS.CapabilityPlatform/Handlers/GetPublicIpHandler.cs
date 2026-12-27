using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-NET-003 — GetPublicIp
/// Returns the machine's public (WAN) IP address by querying a lightweight
/// public echo service. Falls back to a secondary service if the primary fails.
///
/// Risk: Low — read-only; makes an outbound HTTPS request.
/// Idempotent: Yes — same IP unless network changes.
///
/// Primary:   https://api.ipify.org  (returns plain-text IPv4)
/// Secondary: https://ipv4.icanhazip.com (returns plain-text IPv4)
///
/// Argument contract: none required.
/// </summary>
public sealed class GetPublicIpHandler : CapabilityHandlerBase<GetPublicIpArgs>
{
    // Static HttpClient: avoids socket exhaustion; timeout bounded below 30s turn limit.
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        DefaultRequestHeaders = { { "User-Agent", "JARVIS-Assistant/1.0" } }
    };

    private static readonly string[] _endpoints =
    [
        "https://api.ipify.org",
        "https://ipv4.icanhazip.com"
    ];

    public GetPublicIpHandler(ILogger<GetPublicIpHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(GetPublicIpArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        foreach (var endpoint in _endpoints)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var ip = (await Http.GetStringAsync(endpoint, ct).ConfigureAwait(false)).Trim();

                // Basic sanity: must look like an IP address
                if (System.Net.IPAddress.TryParse(ip, out _))
                {
                    sw.Stop();
                    Logger.LogInformation("[CAP-NET-003] Public IP: {Ip} (via {Endpoint})", ip, endpoint);
                    return CapabilityResult.Success(
                        new { publicIp = ip, source = endpoint }, sw.Elapsed);
                }

                Logger.LogWarning("[CAP-NET-003] Endpoint {Endpoint} returned non-IP: {Response}", endpoint, ip);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[CAP-NET-003] Endpoint {Endpoint} failed", endpoint);
            }
        }

        sw.Stop();
        return CapabilityResult.Failure(
            CapabilityFailureCause.Unknown,
            "Could not retrieve public IP — all endpoints failed. Check internet connection.",
            sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.GetPublicIp,
        Version             = SemanticVersion.V1,
        DisplayName         = "Get Public IP",
        Description         = "Returns the machine's public WAN IP address.",
        CategoryCode        = "NET",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "NET.Diagnostics",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(20),
        MaxTimeout          = TimeSpan.FromSeconds(30),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = false,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

// No required arguments; record is kept for consistency with the base class pattern.
public sealed record GetPublicIpArgs;
