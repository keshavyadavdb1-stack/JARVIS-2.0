using System.Diagnostics;
using System.Net.NetworkInformation;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-NET-002 — PingHost
/// Sends ICMP echo requests to a host and returns round-trip times.
///
/// Risk: Low — read-only network diagnostic; no data written, no side-effects.
/// Idempotent: Yes — same host, same result (network conditions permitting).
///
/// Uses System.Net.NetworkInformation.Ping which works without elevation on Windows.
/// Each individual ping is capped at PingTimeoutMs to avoid hanging the turn.
///
/// Argument contract:
///   { "host": string }             — Hostname or IP to ping (required)
///   { "count": int? }              — Number of pings (default 4, max 10)
/// </summary>
public sealed class PingHostHandler : CapabilityHandlerBase<PingHostArgs>
{
    public PingHostHandler(ILogger<PingHostHandler> logger) : base(logger) { }

    private const int PingTimeoutMs = 3000;
    private const int MaxCount      = 10;

    protected override async Task<CapabilityResult> ExecuteAsync(PingHostArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.Host))
            return CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue, "PingHost requires a 'host' argument.");

        var count = Math.Clamp(args.Count ?? 4, 1, MaxCount);
        var host  = args.Host.Trim();

        var results  = new List<PingRoundTrip>();
        var sent     = 0;
        var received = 0;

        using var ping = new Ping();

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            sent++;
            try
            {
                var reply = await ping.SendPingAsync(host, PingTimeoutMs).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    received++;
                    results.Add(new PingRoundTrip(i + 1, reply.RoundtripTime, reply.Address.ToString(), "Success"));
                }
                else
                {
                    results.Add(new PingRoundTrip(i + 1, -1, host, reply.Status.ToString()));
                }
            }
            catch (PingException ex)
            {
                results.Add(new PingRoundTrip(i + 1, -1, host, $"Error: {ex.InnerException?.Message ?? ex.Message}"));
            }

            // Small gap between pings (matches OS behaviour)
            if (i < count - 1)
                await Task.Delay(500, ct).ConfigureAwait(false);
        }

        sw.Stop();
        var loss = sent == 0 ? 100.0 : Math.Round((sent - received) * 100.0 / sent, 1);
        var avgMs = received == 0 ? -1L
            : (long)results.Where(r => r.RoundTripMs >= 0).Average(r => r.RoundTripMs);

        Logger.LogInformation("[CAP-NET-002] Ping {Host}: {Received}/{Sent} received, avg {Avg}ms",
            host, received, sent, avgMs);

        return CapabilityResult.Success(
            new { host, sent, received, packetLossPercent = loss, avgRoundTripMs = avgMs, results },
            sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.PingHost,
        Version             = SemanticVersion.V1,
        DisplayName         = "Ping Host",
        Description         = "Sends ICMP echo requests to a host and reports round-trip times.",
        CategoryCode        = "NET",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "NET.Diagnostics",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(25),
        MaxTimeout          = TimeSpan.FromSeconds(60),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = false,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record PingHostArgs
{
    public required string Host  { get; init; }
    public int?            Count { get; init; }
}

public sealed record PingRoundTrip(int Seq, long RoundTripMs, string Address, string Status);
