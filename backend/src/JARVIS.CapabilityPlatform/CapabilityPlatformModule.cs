using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// Public registration entry point for the Capability Platform module.
/// ADR-012: composition root registers all concrete implementations.
///
/// The ITokenValidator is injected from PolicyAndTrust via the composition root
/// to avoid a circular assembly dependency.
///
/// Usage:
///   services.AddCapabilityPlatform();
///   // then in composition root: wire ITokenValidator from PolicyAndTrust assembly
/// </summary>
public static class CapabilityPlatformModule
{
    public static IServiceCollection AddCapabilityPlatform(this IServiceCollection services)
    {
        services.AddSingleton<JARVIS.CapabilityPlatform.Browser.BrowserSessionStore>();
        services.AddSingleton<IApprovalDetails, JARVIS.CapabilityPlatform.Browser.ActionApprovalDetails>();
        services.AddSingleton<CapabilityRegistry>();
        services.AddSingleton<ICapabilityRegistry>(sp => sp.GetRequiredService<CapabilityRegistry>());

        services.AddSingleton<CapabilityHandlerResolver>();
        services.AddSingleton<ICapabilityHandlerResolver>(sp =>
            sp.GetRequiredService<CapabilityHandlerResolver>());
        services.AddSingleton<ICapabilityArgumentSchemaProvider>(sp =>
            sp.GetRequiredService<CapabilityHandlerResolver>());

        services.AddSingleton<CapabilityHealthTracker>();
        services.AddSingleton<ICapabilityHealth>(sp =>
            sp.GetRequiredService<CapabilityHealthTracker>());

        // CapabilityDispatcher is the IInvokeCapability implementation
        // Requires ITokenValidator to be registered separately by composition root
        services.AddSingleton<IInvokeCapability>(sp => new CapabilityDispatcher(
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<ITokenValidator>(),
            sp.GetRequiredService<ICapabilityHandlerResolver>(),
            sp.GetRequiredService<CapabilityHealthTracker>(),
            sp.GetRequiredService<IJarvisLogger>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<CapabilityDispatcher>>(),
            availability: sp.GetService<ICapabilityAvailability>()));

        services.AddSingleton<ICapabilityCompensation>(sp =>
            new CapabilityCompensationService(
                sp.GetRequiredService<ICapabilityRegistry>(),
                sp.GetRequiredService<IInvokeCapability>(),
                sp.GetRequiredService<IJarvisLogger>()));

        return services;
    }
}
