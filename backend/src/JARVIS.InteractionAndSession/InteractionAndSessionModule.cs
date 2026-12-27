using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.InteractionAndSession;

/// <summary>
        /// Public DI registration for the Interaction and Session module.
        /// ADR-012: composition root wires all implementations.
        /// </summary>
        public static class InteractionAndSessionModule
        {
            public static IServiceCollection AddInteractionAndSession(this IServiceCollection services)
            {
                services.AddSingleton<SessionManager>();
                services.AddSingleton<ISessionManager>(sp => sp.GetRequiredService<SessionManager>());

                services.AddSingleton<TurnLifecycle>(sp => new TurnLifecycle(
                    sp.GetRequiredService<IOrchestrateTurn>(),
                    sp.GetRequiredService<IRequestClassifier>(),
                    sp.GetRequiredService<SessionManager>(),
                    sp.GetRequiredService<IEventBus>(),
                    sp.GetRequiredService<ILogger<TurnLifecycle>>(),
                    // IMemoryWrite injected if available — null-safe, never blocks startup
                    sp.GetService<IMemoryWrite>(),
                    // IConversationHistory injected if available — null-safe, enables turn persistence
                    sp.GetService<IConversationHistory>(),
                    // FactExtractor for AI-assisted fact extraction
                    sp.GetService<FactExtractor>(),
                    // IMemoryGovernance lets a newer single-valued fact replace the older one (F33)
                    sp.GetService<IMemoryGovernance>()));

                services.AddSingleton<ITurnLifecycle>(sp => sp.GetRequiredService<TurnLifecycle>());
                services.AddSingleton<ITurnCancellation>(sp => sp.GetRequiredService<TurnLifecycle>());

                return services;
            }
        }
