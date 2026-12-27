using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-NET-004 — CheckInternetConnection
/// Reports whether the machine has an active internet connection.
///
/// Risk: Low — read-only diagnostic; no data written, no side-effects.
/// Idempotent: Yes.
///
/// Strategy (layered for reliability):
///   1. DNS resolve "dns.google" — fastest; fails if DNS is broken.
///   2. ICMP ping 8.8.8.8 — works even if DNS is broken.
///   3. HTTP HEAD to https://www.gstatic.com/generate_204 — Google's connectivity probe.
/// Returns Connected=true as soon as any method succeeds.
///
/// Argument contract:
///   { "host": string? }  — Custom host to test against (optional; defaults to above)
/// </summary>
public sealed class CheckInternetConnectionHandler : CapabilityHandlerBase<CheckInternetConnectionArgs>
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public CheckInternetConnectionHandler(ILogger<CheckInternetConnectionHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(
        CheckInternetConnectionArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var testHost = string.IsNullOrWhiteSpace(args.Host) ? "dns.google" : args.Host.Trim();

        // ── Method 1: DNS resolution ──────────────────────────────────────────
        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(TimeSpan.FromSeconds(3));

            var addresses = await Dns.GetHostAddressesAsync(testHost, dnsCts.Token).ConfigureAwait(false);
            if (addresses.Length > 0)
            {
                sw.Stop();
                Logger.LogInformation("[CAP-NET-004] Connected (DNS resolved {Host} → {Ip})",
                    testHost, addresses[0]);
                return CapabilityResult.Success(
                    new { connected = true, method = "DNS", testedHost = testHost,
                          latencyMs = sw.ElapsedMilliseconds },
                    sw.Elapsed);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CAP-NET-004] DNS method failed, trying ICMP");
        }

        // ── Method 2: ICMP ping to 8.8.8.8 ───────────────────────────────────
        try
        {
            using var ping  = new Ping();
            var reply = await ping.SendPingAsync("8.8.8.8", 3000).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                sw.Stop();
                Logger.LogInformation("[CAP-NET-004] Connected (ICMP ping to 8.8.8.8, {Rtt}ms)",
                    reply.RoundtripTime);
                return CapabilityResult.Success(
                    new { connected = true, method = "ICMP", testedHost = "8.8.8.8",
                          latencyMs = reply.RoundtripTime },
                    sw.Elapsed);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CAP-NET-004] ICMP method failed, trying HTTP");
        }

        // ── Method 3: HTTP HEAD to Google's captive-portal probe ─────────────
        try
        {
            using var httpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            httpCts.CancelAfter(TimeSpan.FromSeconds(5));

            var req = new HttpRequestMessage(HttpMethod.Head,
                "https://www.gstatic.com/generate_204");
            var response = await Http.SendAsync(req, httpCts.Token).ConfigureAwait(false);

            if ((int)response.StatusCode is 204 or 200)
            {
                sw.Stop();
                Logger.LogInformation("[CAP-NET-004] Connected (HTTP probe {Code})",
                    response.StatusCode);
                return CapabilityResult.Success(
                    new { connected = true, method = "HTTP", testedHost = "gstatic.com",
                          latencyMs = sw.ElapsedMilliseconds },
                    sw.Elapsed);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[CAP-NET-004] HTTP method failed");
        }

        // All methods failed
        sw.Stop();
        Logger.LogInformation("[CAP-NET-004] No internet connection detected");
        return CapabilityResult.Success(
            new { connected = false, method = "all-failed", testedHost = testHost,
                  latencyMs = sw.ElapsedMilliseconds },
            sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.CheckInternetConnection,
        Version             = SemanticVersion.V1,
        DisplayName         = "Check Internet Connection",
        Description         = "Reports whether the machine has an active internet connection.",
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

public sealed record CheckInternetConnectionArgs
{
    public string? Host { get; init; }
}
