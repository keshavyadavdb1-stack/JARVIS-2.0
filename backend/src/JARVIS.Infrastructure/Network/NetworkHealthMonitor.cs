using System.Net.NetworkInformation;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Network;

/// <summary>
/// Publishes EVT-05 <see cref="InternetStatusChanged"/> on tri-state network
/// health transitions (healthy / degraded / offline). ADR-021.
/// </summary>
public sealed class NetworkHealthMonitor : IDisposable
{
    public const string TierHealthy  = "healthy";
    public const string TierDegraded = "degraded";
    public const string TierOffline  = "offline";

    private readonly IEventBus _bus;
    private readonly ILogger<NetworkHealthMonitor> _logger;
    private readonly Timer _ticker;
    private string? _current;

    public NetworkHealthMonitor(IEventBus bus, ILogger<NetworkHealthMonitor> logger)
    {
        _bus = bus;
        _logger = logger;
        _ticker = new Timer(OnTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public string? CurrentTier => _current;

    public void Start()
    {
        PublishIfChanged(Classify(), "startup probe");
        _ticker.Change(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public static string Classify(bool? networkAvailableOverride = null, bool? hasOperationalNicOverride = null)
    {
        var available = networkAvailableOverride ?? NetworkInterface.GetIsNetworkAvailable();
        if (!available || hasOperationalNicOverride is false)
            return TierOffline;

        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces();
            var up = nics.Any(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel);
            if (!up) return TierOffline;

            var hasGateway = nics.Any(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.GetIPProperties().GatewayAddresses.Any(g => g.Address is not null));
            return hasGateway ? TierHealthy : TierDegraded;
        }
        catch
        {
            return available ? TierDegraded : TierOffline;
        }
    }

    private void OnTick(object? _)
    {
        try { PublishIfChanged(Classify(), "periodic probe"); }
        catch (Exception ex) { _logger.LogDebug(ex, "Network health probe failed"); }
    }

    public void PublishIfChanged(string next, string basis)
    {
        if (string.Equals(next, _current, StringComparison.Ordinal))
            return;

        var prior = _current ?? "offline";
        _current = next;
        _bus.Publish(new InternetStatusChanged
        {
            CorrelationId  = CorrelationId.New(),
            PriorTier      = prior,
            NewTier        = next,
            DetectionBasis = basis
        });
        _logger.LogInformation("[Network] health {Prior} → {Next} ({Basis})", prior, next, basis);
    }

    public void Dispose() => _ticker.Dispose();
}
