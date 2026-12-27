using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.PluginPlatform;

public static class PluginPlatformModule
{
    public static IServiceCollection AddPluginPlatform(this IServiceCollection services, string? signerThumbprint = null)
    {
        // Register core plugin infrastructure
        services.AddSingleton<IPluginRegistry, PluginRegistry>();
        services.AddSingleton<PluginDiscoveryService>();
        var expectedSigner = signerThumbprint ?? PluginBinaryTrust.UnconfiguredSigner;
        services.AddSingleton(sp => new PluginLoader(sp.GetRequiredService<IPluginRegistry>(),
            sp.GetRequiredService<ILogger<PluginLoader>>(), sp.GetRequiredService<IAuthenticodeVerifier>(), expectedSigner));
        services.AddSingleton<PluginExecutor>();
        
        services.AddSingleton<PluginLifecycleService>(sp =>
        {
            var db = sp.GetRequiredService<JarvisDatabase>();
            var bus = sp.GetRequiredService<IEventBus>();
            var logger = sp.GetRequiredService<ILogger<PluginLifecycleService>>();
            var verifier = sp.GetRequiredService<IAuthenticodeVerifier>();

            // Create the lifecycle service first (without monitor) to wire the callback
            PluginLifecycleService? lifecycleService = null;
            
            // Create resource monitor with callback to RecordFaultAsync (review finding #4)
            var resourceMonitorLogger = sp.GetRequiredService<ILogger<PluginResourceMonitor>>();
            var resourceMonitor = new PluginResourceMonitor(
                recordFaultCallback: async (pluginId, reason) =>
                {
                    if (lifecycleService != null)
                    {
                        await lifecycleService.RecordFaultAsync(pluginId, reason);
                    }
                },
                resourceMonitorLogger,
                PluginResourceLimits.Default);

            // Hot reload stays off: reloading a changed binary would bypass the Authenticode
            // check InstallAsync performs. PluginHotReloader is kept for when reloads verify.
            lifecycleService = new PluginLifecycleService(db, bus, logger, verifier, hotReloader: null, resourceMonitor, expectedSigner);
            return lifecycleService;
        });
        
        services.AddSingleton<IPluginLifecycle>(sp => sp.GetRequiredService<PluginLifecycleService>());
        services.AddSingleton<IPluginHealth>(sp => sp.GetRequiredService<PluginLifecycleService>());
        return services;
    }
}
