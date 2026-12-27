using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.Understanding;

/// <summary>
/// Public DI registration entry point for the Understanding module.
/// ADR-012: composition root wires all implementations.
/// </summary>
public static class UnderstandingModule
{
    public static IServiceCollection AddUnderstanding(this IServiceCollection services)
    {
        // AI Intent Classifier for natural language understanding
        // Requires IGenerate (AI Gateway) and ICapabilityRegistry (for dynamic capability discovery)
        // Explicit factory registration with error handling to diagnose initialization failures
        services.AddSingleton<AIIntentClassifier>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<AIIntentClassifier>>();
            try
            {
                logger.LogInformation("[UnderstandingModule] Constructing AIIntentClassifier...");
                
                var aiGateway = sp.GetRequiredService<IGenerate>();
                logger.LogDebug("[UnderstandingModule] ✓ IGenerate dependency resolved");
                
                var registry = sp.GetRequiredService<ICapabilityRegistry>();
                logger.LogDebug("[UnderstandingModule] ✓ ICapabilityRegistry dependency resolved");
                
                var classifier = new AIIntentClassifier(aiGateway, registry, logger,
                    sp.GetService<ICapabilityArgumentSchemaProvider>(),
                    sp.GetService<ICapabilityAvailability>());
                logger.LogInformation("[UnderstandingModule] ✓✓✓ AIIntentClassifier constructed successfully");
                
                return classifier;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[UnderstandingModule] 🔴 FAILED to construct AIIntentClassifier - AI intent recognition will be unavailable. Error: {Message}", ex.Message);
                throw; // Re-throw to prevent silent failures
            }
        });
        
        // Prompt Compiler v1 — Conservative, deterministic optimization
        services.AddSingleton<IPromptCompiler, PromptCompiler>();
        services.AddSingleton<ICompilationStrategy, FillerRemovalForClassificationStrategy>();  // IntentClassification
        services.AddSingleton<ICompilationStrategy, FillerRemovalForCompoundStrategy>();  // CompoundDecomposition
        services.AddSingleton<ICompilationStrategy, FillerRemovalForActionPlanningStrategy>();  // ActionPlanning
        services.AddSingleton<ICompilationStrategy, FillerRemovalForConversationalStrategy>();  // ConversationalChat
        services.AddSingleton<ICompilationStrategy, CompoundNormalizationStrategy>();
        services.AddSingleton<ICompilationStrategy, ConversationalPassthroughStrategy>();
        services.AddSingleton<ICompilationStrategy, ActionPlanningExtractionStrategy>();

        // RequestClassifier now receives AIIntentClassifier and IPromptCompiler via factory
        services.AddSingleton<IRequestClassifier>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<RequestClassifier>>();
            try
            {
                // Try to get AIIntentClassifier - if it fails, RequestClassifier works without it
                var aiIntent = sp.GetService<AIIntentClassifier>(); // GetService (not GetRequiredService) - nullable
                
                if (aiIntent == null)
                {
                    logger.LogWarning("[UnderstandingModule] AIIntentClassifier not available - RequestClassifier will use deterministic patterns only");
                }
                else
                {
                    logger.LogInformation("[UnderstandingModule] ✓ AIIntentClassifier injected into RequestClassifier");
                }

                // Prompt Compiler (optional)
                var promptCompiler = sp.GetService<IPromptCompiler>();
                if (promptCompiler != null)
                {
                    logger.LogInformation("[UnderstandingModule] ✓ PromptCompiler injected into RequestClassifier");
                }

                // FEAT-CTX-001: Inject entity context tracker and pronoun resolver
                var entityContext = sp.GetRequiredService<JARVIS.Contracts.Interfaces.IEntityContextTracker>();
                var pronounResolver = sp.GetService<PronounResolver>();
                
                return new RequestClassifier(logger, aiIntent, entityContext, pronounResolver, promptCompiler,
                    sp.GetService<ISessionFactTopics>());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[UnderstandingModule] Failed to construct RequestClassifier");
                throw;
            }
        });
        
        // RequestClassifier implements ICompoundCompiler — register AFTER RequestClassifier
        // to avoid circular dependency (RequestClassifier does NOT inject ICompoundCompiler)
        services.AddSingleton<ICompoundCompiler>(sp => 
            sp.GetRequiredService<RequestClassifier>());

        services.AddSingleton<IPlanProposalDraft, PlanProposalDraft>();
        
        // ADR-041: Compound command support

        // FEAT-CTX-001: Pronoun resolution
        services.AddSingleton<PronounResolver>(sp =>
            new PronounResolver(sp.GetRequiredService<ILogger<PronounResolver>>()));
        
        return services;
    }
}
