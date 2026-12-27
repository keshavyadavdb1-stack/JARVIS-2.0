using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.ContextService;

/// <summary>
/// DI registration for Context Service (IFC-CS-01).
/// Depends on IMemoryRetrieve being registered before this is called.
/// Prompt Compiler v1: IPromptCompiler injected if available.
/// </summary>
public static class ContextServiceModule
{
    public static IServiceCollection AddContextService(this IServiceCollection services)
    {
        services.AddSingleton<IAssembleContext>(sp => new ContextAssembler(
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<ContextAssembler>>(),
            // IConversationContextBuilder injected if available — null-safe, enables history injection
            sp.GetService<IConversationContextBuilder>(),
            // IPromptCompiler injected if available — null-safe, enables CurrentTurn compilation
            sp.GetService<IPromptCompiler>(),
            sp.GetService<IMemoryPIIDetector>()));
        return services;
    }
}
