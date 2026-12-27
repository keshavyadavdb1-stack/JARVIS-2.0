using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Reasoning;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Public DI registration for the Orchestration Kernel module.
/// ADR-012: all wiring via the composition root.
///
/// Dependencies injected:
///   IRequestClassifier, IPlanProposalDraft   — from Understanding
///   IAuthorizeExecution                      — from PolicyAndTrust
///   IInvokeCapability, ICapabilityRegistry   — from CapabilityPlatform
///   IAssembleContext                         — from ContextService
///   IGenerate + IProposePlan                 — from AIGateway
///   IJarvisLogger, IEventBus                 — from Infrastructure
/// </summary>
public static class OrchestrationKernelModule
{
    public static IServiceCollection AddOrchestrationKernel(this IServiceCollection services)
    {
        services.AddSingleton<IActionPlanValidation>(sp =>
            new ActionPlanValidator(sp.GetRequiredService<ICapabilityRegistry>()));

        // BUG-022: Static fallback responses for conversational inputs
        services.AddSingleton<ConversationalFallbackService>();

        // FEAT-CTX-001/002: Entity context tracking with disk persistence for pronoun resolution
        services.AddSingleton<EntityContextStack>(sp => new EntityContextStack(
            capacity: 5,
            agingThreshold: TimeSpan.FromMinutes(5),
            configuration: sp.GetRequiredService<IConfiguration>(),
            logger: sp.GetRequiredService<ILogger<EntityContextStack>>()));
        services.AddSingleton<IEntityContextTracker, EntityContextTracker>();

        // Universal Task Planner & Execution Engine
        services.AddSingleton<ITaskPlanner, AiTaskPlanner>();
        services.AddSingleton<IExecutionPlanValidator, ExecutionPlanValidator>();
        services.AddSingleton<ITaskOrchestrator>(sp => new LocalTaskOrchestrator(
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IExecutionPlanValidator>(),
            sp.GetRequiredService<IAuthorizationGate>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IPlanPersistence>(),
            sp.GetRequiredService<IVerificationEngine>(),
            sp.GetRequiredService<ILogger<LocalTaskOrchestrator>>()));
        services.AddSingleton<IAuthorizationGate, DefaultAuthorizationGate>();
        services.AddSingleton<IPlanPersistence, FilePlanPersistence>();
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();

        services.AddSingleton<ResultReasoningOptions>(_ => new ResultReasoningOptions());
        services.AddSingleton(sp => new RecentResultStore(sp.GetRequiredService<ResultReasoningOptions>()));
        services.AddSingleton(sp => new ResultReasoner(
            sp.GetRequiredService<IGenerate>(),
            sp.GetRequiredService<ResultReasoningOptions>(),
            sp.GetRequiredService<RecentResultStore>(),
            time: null,
            policy: null,
            logger: sp.GetService<ILogger<ResultReasoner>>()));

        services.AddSingleton<IOrchestrateTurn>(sp => new TurnOrchestrator(
            sp.GetRequiredService<IRequestClassifier>(),
            sp.GetRequiredService<IPlanProposalDraft>(),
            sp.GetRequiredService<IActionPlanValidation>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IAssembleContext>(),
            sp.GetRequiredService<IGenerate>(),
            sp.GetRequiredService<IProposePlan>(),
            sp.GetRequiredService<IJarvisLogger>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<IPermissionPromptSurface>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<ILogger<TurnOrchestrator>>(),
            sp.GetRequiredService<IEntityContextTracker>(),
            sp.GetRequiredService<ConversationalFallbackService>(),
            sp.GetService<IDashboardAnalytics>(),
            sp.GetService<JARVIS.Understanding.AICompoundDecomposer>(),  // aiDecomposer (optional)
            null, // compoundCompiler (optional - not implemented yet)
            sp.GetRequiredService<ITaskPlanner>(),
            sp.GetRequiredService<IExecutionPlanValidator>(),
            sp.GetRequiredService<ITaskOrchestrator>(),
            sp.GetRequiredService<IAuthorizationGate>(),
            sp.GetRequiredService<IPlanPersistence>(),
            sp.GetRequiredService<IVerificationEngine>(),
            sp.GetService<ICapabilityArgumentSchemaProvider>(),
            sp.GetService<IApprovalDetails>(),
            sp.GetService<ICapabilityAvailability>(),
            sp.GetRequiredService<ResultReasoner>()));

        return services;
    }
}
