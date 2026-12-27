using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.BrowserBridge;

/// <summary>
/// PHASE 3: Dependency injection module for browser bridge.
/// </summary>
public static class BrowserBridgeModule
{
    public static IServiceCollection AddBrowserBridge(
        this IServiceCollection services,
        int port = BrowserBridgeServer.DefaultPort)
    {
        services.AddSingleton<BrowserBridgeServer>(sp =>
            new BrowserBridgeServer(
                sp.GetRequiredService<ILogger<BrowserBridgeServer>>(),
                sp.GetRequiredService<ILoggerFactory>(),
                port));

        services.AddSingleton<JARVIS.Contracts.Interfaces.IBrowserFormBridge>(sp => sp.GetRequiredService<BrowserBridgeServer>());
        return services;
    }
}
