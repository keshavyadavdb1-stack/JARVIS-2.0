using System.Diagnostics;
using System.Net.NetworkInformation;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-017 — GetNetworkInfo
/// Returns information about network adapters and their connection status.
///
/// Risk: Low — read-only diagnostics.
/// Idempotent: yes.
///
/// Uses NetworkInterface.GetAllNetworkInterfaces() to enumerate adapters.
/// Excludes loopback interfaces and extracts IP addresses.
/// </summary>
public sealed class GetNetworkInfoHandler : CapabilityHandlerBase<GetNetworkInfoArgs>
{
    public GetNetworkInfoHandler(ILogger<GetNetworkInfoHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(
        GetNetworkInfoArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var adapters = await SyncHelper.RunAsync(() => GetNetworkAdapters(), ct);

            sw.Stop();
            Logger.LogDebug("[CAP-SYS-017] Network info: {Count} adapters", adapters.Count);

            return CapabilityResult.Success(
                new { adapters }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-017] Failed to get network info");
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Network info error: {ex.Message}", sw.Elapsed);
        }
    }

    private static List<NetworkAdapterInfo> GetNetworkAdapters()
    {
        var adapters = new List<NetworkAdapterInfo>();
        foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Exclude loopback
            if (iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            try
            {
                var ipProperties = iface.GetIPProperties();
                var ipAddresses = ipProperties.UnicastAddresses
                    .Select(addr => addr.Address.ToString())
                    .ToList();

                var macAddress = iface.GetPhysicalAddress().ToString();
                // Format MAC address with colons (XX:XX:XX:XX:XX:XX)
                if (!string.IsNullOrEmpty(macAddress) && macAddress.Length == 12)
                {
                    macAddress = string.Join(":",
                        Enumerable.Range(0, 6).Select(i => macAddress.Substring(i * 2, 2)));
                }

                adapters.Add(new NetworkAdapterInfo(
                    Name: iface.Name,
                    Description: iface.Description,
                    Status: iface.OperationalStatus.ToString(),
                    Type: iface.NetworkInterfaceType.ToString(),
                    Speed: iface.Speed / 1_000_000, // Convert to Mbps
                    MacAddress: macAddress,
                    IpAddresses: ipAddresses));
            }
            catch
            {
                // Skip inaccessible adapter
            }
        }

        return adapters;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.GetNetworkInfo,
        Version          = SemanticVersion.V1,
        DisplayName      = "Get Network Info",
        Description      = "Returns information about network adapters and their connection status.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Info.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous network enumeration.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetNetworkInfoArgs
{
    // No required arguments
}

public sealed record NetworkAdapterInfo(
    string Name,
    string Description,
    string Status,
    string Type,
    long Speed,
    string MacAddress,
    List<string> IpAddresses);
