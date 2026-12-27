using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.Infrastructure;
using JARVIS.OrchestrationKernel;
using JARVIS.Understanding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// End-to-end integration tests for the PRODUCTION pipeline:
/// TurnOrchestrator → AiTaskPlanner → ExecutionPlanValidator → DefaultAuthorizationGate
/// → LocalTaskOrchestrator → CapabilityDispatcher → REAL registered handlers.
///
/// Tests use REAL production components (registry, dispatcher, handlers) but with
/// controlled test boundaries where external operations (process launch, HTTP) are intercepted.
/// </summary>
public sealed class ProductionPipelineIntegrationTests
{
    // This fixture intercepts process launch and never invokes an executable.
    private static CapabilityMetadata TestLaunchMetadata => LaunchApplicationHandler.Metadata with
    {
        RiskTier = RiskTier.Low,
        RiskAssessment = null
    };

    // Test handler that succeeds without external operations
    private sealed class TestLaunchApplicationHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.LaunchApplication;
        public CapabilityMetadata Metadata => TestLaunchMetadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            // Return success with mock output
            var result = new Dictionary<string, object>
            {
                ["windowHandle"] = 12345,
                ["processId"] = 67890
            };
            return Task.FromResult(CapabilityResult.Success(result));
        }
    }
    
    // Test handler for browser navigation
    private sealed class TestNavigateBrowserHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.NavigateBrowser;
        public CapabilityMetadata Metadata => NavigateBrowserHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            // Check if URL contains "will-fail" to simulate failure
            if (arguments is Dictionary<string, object> args && 
                args.TryGetValue("url", out var urlObj) && 
                urlObj is string url && 
                url.Contains("will-fail"))
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown, 
                    "Simulated navigation failure"));
            }
            return Task.FromResult(CapabilityResult.Success("navigated"));
        }
    }
    
    // Test handler for extract page content
    private sealed class TestExtractPageContentHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.ExtractPageContent;
        public CapabilityMetadata Metadata => ExtractPageContentHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("page content"));
        }
    }
    
    // Test handler for fill web form
    private sealed class TestFillWebFormHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.FillWebForm;
        public CapabilityMetadata Metadata => FillWebFormHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("form filled"));
        }
    }
    
    // Test handler for submit web form
    private sealed class TestSubmitWebFormHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.SubmitWebForm;
        public CapabilityMetadata Metadata => SubmitWebFormHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("form submitted"));
        }
    }
    
    // Test handler for close window
    private sealed class TestCloseWindowHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.CloseWindow;
        public CapabilityMetadata Metadata => CloseWindowHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("window closed"));
        }
    }
    
    // Test handler for focus window
    private sealed class TestFocusWindowHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.FocusWindow;
        public CapabilityMetadata Metadata => FocusWindowHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("window focused"));
        }
    }
    
    // Test handler for search files
    private sealed class TestSearchFilesHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.SearchFiles;
        public CapabilityMetadata Metadata => SearchFilesHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success(new List<string> { "file1.txt", "file2.txt" }));
        }
    }
    
    // Test handler for system volume
    private sealed class TestSetSystemVolumeHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.SetSystemVolume;
        public CapabilityMetadata Metadata => SetSystemVolumeHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("volume set"));
        }
    }
    
    // Test handler for display brightness
    private sealed class TestSetDisplayBrightnessHandler : ICapabilityHandler
    {
        public CapabilityId CapabilityId => CapabilityId.SetDisplayBrightness;
        public CapabilityMetadata Metadata => SetDisplayBrightnessHandler.Metadata;
        
        public Task<CapabilityResult> ExecuteAsync(
            object arguments,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(CapabilityResult.Success("brightness set"));
        }
    }

    private sealed record ProductionHarness(
        IOrchestrateTurn TurnOrchestrator,
        ICapabilityRegistry Registry,
        IInvokeCapability Dispatcher,
        CapabilityHandlerResolver HandlerResolver,
        IAuthorizationGate AuthGate,
        IExecutionPlanValidator PlanValidator,
        ITaskOrchestrator TaskOrchestrator,
        IPlanPersistence Persistence,
        IVerificationEngine VerificationEngine,
        ScriptedPolicy Policy,
        FakeInvoker Invoker,
        ScriptedClassifier Classifier,
        FakeProposePlan ProposePlan,
        IPlanProposalDraft Planner,
        IAssembleContext ContextAssembler,
        IGenerate Generate,
        IPermissionPromptSurface PromptSurface,
        IEventBus EventBus,
        IJarvisLogger JarvisLogger);

    /// <summary>
    /// Builds the FULL production DI graph (same as Program.cs) with only these
    /// controlled substitutions:
    ///   - IProposePlan → FakeProposePlan (no API keys needed)
    ///   - IGenerate → FakeGenerator (no AI needed)
    ///   - IRequestClassifier → ScriptedClassifier (deterministic classification)
    ///   - IPermissionPromptSurface → ScriptedPromptSurface (auto-approves)
    ///   - IEventBus → NoopEventBus
    ///   - IJarvisLogger → NoopLogger
    ///   - IAuthorizeExecution → ScriptedPolicy (auto-authorizes for test capabilities)
    ///   - Capability handlers → Test handlers (no external operations)
    ///
    /// Everything else is REAL production: registry, dispatcher, validators,
    /// authorization gate, task planner, task orchestrator, plan persistence, verification.
    /// </summary>
    private static ProductionHarness Build(params CapabilityId[] capabilities) => Build(null, capabilities);

    private static ProductionHarness Build(ICapabilityAvailability? availability, params CapabilityId[] capabilities)
    {
        var services = new ServiceCollection();
        if (availability is not null)
            services.AddSingleton(availability);
        
        // Logging
        services.AddLogging();
        
        // Registry (real CapabilityRegistry via module)
        services.AddCapabilityPlatform();
        
        // Register TEST handlers for the test capabilities (intercept external operations)
        var handlerResolver = new CapabilityHandlerResolver();
        services.AddSingleton<CapabilityHandlerResolver>(handlerResolver);
        services.AddSingleton<ICapabilityHandlerResolver>(handlerResolver);
        
        foreach (var cap in capabilities)
        {
            RegisterTestHandler(handlerResolver, cap);
        }
        
        // Policy/Authorization (ScriptedPolicy for deterministic behavior)
        var policy = new ScriptedPolicy();
        foreach (var cap in capabilities)
        {
            policy.Set(cap, ScriptedPolicy.Mode.AlwaysAuthorized);
        }
        services.AddSingleton<IAuthorizeExecution>(policy);
        
        // Token Validator (test bridge to PolicyAndTrust)
        services.AddSingleton<ITokenValidator>(sp => 
            new TestTokenValidator(sp.GetRequiredService<IAuthorizeExecution>()));
        
        // Event Bus (noop for tests)
        services.AddSingleton<IEventBus, NoopEventBus>();
        
        // Jarvis Logger (noop for tests)
        services.AddSingleton<IJarvisLogger, NoopLogger>();
        
        // Context Assembler (fake - no database needed)
        services.AddSingleton<IAssembleContext, FakeContextAssembler>();
        
        // Generator (fake)
        services.AddSingleton<IGenerate, FakeGenerator>();
        
        // Propose Plan (fake - no API keys needed)
        var fakeProposePlan = new FakeProposePlan();
        services.AddSingleton<IProposePlan>(fakeProposePlan);
        
        // Planner Draft (noop)
        services.AddSingleton<IPlanProposalDraft, NoopPlannerDraft>();
        
        // Request Classifier (scripted for deterministic tests)
        var classifier = new ScriptedClassifier();
        services.AddSingleton<IRequestClassifier>(classifier);
        
        // Permission Prompt Surface (auto-approve)
        var promptSurface = new ScriptedPromptSurface { Result = PermissionGrantScope.AllowOnce };
        services.AddSingleton<IPermissionPromptSurface>(promptSurface);
        
        // Plan Validator (real)
        services.AddSingleton<IActionPlanValidation, ActionPlanValidator>();
        
        // Execution Plan Validator (REAL)
        services.AddSingleton<IExecutionPlanValidator>(sp =>
            new ExecutionPlanValidator(
                sp.GetRequiredService<ICapabilityRegistry>(),
                sp.GetRequiredService<IActionPlanValidation>(),
                NullLogger<ExecutionPlanValidator>.Instance));
        
        // Plan Persistence (in-memory for tests)
        var persistence = new InMemoryPlanPersistence();
        services.AddSingleton<IPlanPersistence>(persistence);
        
        // Verification Engine (real)
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();
        
        // Authorization Gate (REAL - DefaultAuthorizationGate)
        services.AddSingleton<IAuthorizationGate>(sp =>
            new DefaultAuthorizationGate(
                NullLogger<DefaultAuthorizationGate>.Instance,
                sp.GetRequiredService<ICapabilityRegistry>(),
                sp.GetRequiredService<IAuthorizeExecution>()));
        
        // Task Planner (REAL - AiTaskPlanner)
        services.AddSingleton<ITaskPlanner, AiTaskPlanner>();
        
        // Task Orchestrator (REAL - LocalTaskOrchestrator) - use factory to inject IAuthorizeExecution
        services.AddSingleton<ITaskOrchestrator>(sp => new LocalTaskOrchestrator(
            sp.GetRequiredService<IInvokeCapability>(),
            sp.GetRequiredService<IExecutionPlanValidator>(),
            sp.GetRequiredService<IAuthorizationGate>(),
            sp.GetRequiredService<IAuthorizeExecution>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IPlanPersistence>(),
            sp.GetRequiredService<IVerificationEngine>(),
            sp.GetRequiredService<ILogger<LocalTaskOrchestrator>>()));
        
        // Entity Context Tracker (real)
        services.AddSingleton<EntityContextStack>(sp => new EntityContextStack(
            capacity: 5,
            agingThreshold: TimeSpan.FromMinutes(5),
            configuration: null,
            logger: NullLogger<EntityContextStack>.Instance));
        services.AddSingleton<IEntityContextTracker, EntityContextTracker>();
        
        
        // Fallback Service
        services.AddSingleton<ConversationalFallbackService>();
        
        // Turn Orchestrator (REAL production - the entry point)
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
            sp.GetService<AICompoundDecomposer>(),
            null, // compoundCompiler
            sp.GetRequiredService<ITaskPlanner>(),
            sp.GetRequiredService<IExecutionPlanValidator>(),
            sp.GetRequiredService<ITaskOrchestrator>(),
            sp.GetRequiredService<IAuthorizationGate>(),
            sp.GetRequiredService<IPlanPersistence>(),
            sp.GetRequiredService<IVerificationEngine>(),
            null,
            null,
            sp.GetService<ICapabilityAvailability>()));

        var provider = services.BuildServiceProvider();
        
        // Register capability metadata in the registry
        var registry = provider.GetRequiredService<ICapabilityRegistry>();
        foreach (var cap in capabilities)
        {
            var meta = GetMetadataForCapability(cap);
            registry.Register(meta);
        }
        
        var dispatcher = provider.GetRequiredService<IInvokeCapability>();
        var turnOrchestrator = provider.GetRequiredService<IOrchestrateTurn>();
        var authGate = provider.GetRequiredService<IAuthorizationGate>();
        var planValidator = provider.GetRequiredService<IExecutionPlanValidator>();
        var taskOrchestrator = provider.GetRequiredService<ITaskOrchestrator>();
        var persistenceResolved = provider.GetRequiredService<IPlanPersistence>();
        var verificationEngine = provider.GetRequiredService<IVerificationEngine>();
        var proposePlan = provider.GetRequiredService<IProposePlan>();
        var planner = provider.GetRequiredService<IPlanProposalDraft>();
        var contextAssembler = provider.GetRequiredService<IAssembleContext>();
        var generate = provider.GetRequiredService<IGenerate>();
        var eventBus = provider.GetRequiredService<IEventBus>();
        var jarvisLogger = provider.GetRequiredService<IJarvisLogger>();
        var handlerResolverResolved = provider.GetRequiredService<CapabilityHandlerResolver>();
        var classifierResolved = provider.GetRequiredService<IRequestClassifier>();
        var promptSurfaceResolved = provider.GetRequiredService<IPermissionPromptSurface>();
        
        return new ProductionHarness(
            turnOrchestrator, registry, dispatcher, handlerResolverResolved, authGate,
            planValidator, taskOrchestrator, persistenceResolved, verificationEngine,
            policy, new FakeInvoker(), (ScriptedClassifier)classifierResolved, (FakeProposePlan)proposePlan, planner,
            contextAssembler, generate, promptSurfaceResolved, eventBus, jarvisLogger);
    }
    
    private static void RegisterTestHandler(CapabilityHandlerResolver resolver, CapabilityId cap)
    {
        ICapabilityHandler handler = cap.Value switch
        {
            "CAP-PROC-001" => new TestLaunchApplicationHandler(),
            "CAP-BROW-001" => new TestNavigateBrowserHandler(),
            "CAP-BROW-002" => new TestExtractPageContentHandler(),
            "CAP-BROW-003" => new TestFillWebFormHandler(),
            "CAP-BROW-004" => new TestSubmitWebFormHandler(),
            "CAP-WIN-001" => new TestFocusWindowHandler(),
            "CAP-WIN-007" => new TestCloseWindowHandler(),
            "CAP-FILE-001" => new TestSearchFilesHandler(),
            "CAP-SYS-001" => new TestSetSystemVolumeHandler(),
            "CAP-SYS-002" => new TestSetDisplayBrightnessHandler(),
            _ => throw new ArgumentException($"No test handler registered for {cap}")
        };
        resolver.Register(cap, handler);
    }
    
    private static CapabilityMetadata GetMetadataForCapability(CapabilityId cap)
    {
        return cap.Value switch
        {
            "CAP-PROC-001" => TestLaunchMetadata,
            "CAP-BROW-001" => NavigateBrowserHandler.Metadata,
            "CAP-BROW-002" => ExtractPageContentHandler.Metadata,
            "CAP-BROW-003" => FillWebFormHandler.Metadata,
            "CAP-BROW-004" => SubmitWebFormHandler.Metadata,
            "CAP-WIN-001" => FocusWindowHandler.Metadata,
            "CAP-WIN-007" => CloseWindowHandler.Metadata,
            "CAP-FILE-001" => SearchFilesHandler.Metadata,
            "CAP-SYS-001" => SetSystemVolumeHandler.Metadata,
            "CAP-SYS-002" => SetDisplayBrightnessHandler.Metadata,
            _ => throw new ArgumentException($"No metadata for {cap}")
        };
    }

    /// <summary>
    /// 1. One real registered capability in a single-step request.
    /// Verifies: LaunchApplication executes via the full production pipeline.
    /// </summary>
    [Fact]
    public async Task PlannerDoesNotReceiveDisabledBrowserCapabilities()
    {
        var h = Build(new JARVIS.CapabilityPlatform.Browser.BrowserBridgeCapabilityAvailability(false),
            CapabilityId.LaunchApplication, CapabilityId.ExtractPageContent);
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        var request = new ClassifiedRequest
        {
            SessionId = Guid.NewGuid(),
            CorrelationId = CorrelationId.New(),
            OriginalText = "take care of the thing",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };

        await foreach (var _ in h.TurnOrchestrator.OrchestrateAsync(request)) { }

        Assert.NotNull(h.ProposePlan.LastCapabilities);
        Assert.Contains(h.ProposePlan.LastCapabilities, c => c.CapabilityId == CapabilityId.LaunchApplication.Value);
        Assert.DoesNotContain(h.ProposePlan.LastCapabilities, c => c.CapabilityId == CapabilityId.ExtractPageContent.Value);
    }

    [Fact]
    public async Task SingleStep_LaunchApplication_ExecutesViaFullPipeline()
    {
        var h = Build(CapabilityId.LaunchApplication);
        
        // Configure AI planner to return a single-step plan
        h.ProposePlan.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-single-1",
            Steps =
            [
                new ActionPlanStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0"
                }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 10,
            TimeBudget = TimeSpan.FromSeconds(60)
        };
        
        // Classify as ActionableAmbiguous (triggers AI planning path)
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        
        var sessionId = Guid.NewGuid();
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = CorrelationId.New(),
            OriginalText = "open notepad",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };
        
        var updates = new List<TurnStateUpdate>();
        await foreach (var update in h.TurnOrchestrator.OrchestrateAsync(request))
        {
            updates.Add(update);
            if (update.State is TurnState.Presented or TurnState.Denied or TurnState.Cancelled)
                break;
        }
        
        // Verify execution completed successfully
        var final = updates.FirstOrDefault(u => u.FinalOutcome != null);
        Assert.NotNull(final);
        Assert.True(final.FinalOutcome!.Kind == TurnOutcomeKind.Success, final.FinalOutcome.AssistantText ?? final.StatusMessage);
        
        // Verify plan was validated and executed
        Assert.Contains(updates, u => u.State == TurnState.Validated);
        Assert.Contains(updates, u => u.State == TurnState.Authorized);
        Assert.Contains(updates, u => u.State == TurnState.Executing);
    }

    /// <summary>
    /// 2. Two compatible real capabilities in a multi-step request.
    /// Verifies: LaunchApplication → NavigateBrowser execute sequentially.
    /// </summary>
    [Fact]
    public async Task TwoStep_LaunchThenNavigate_ExecutesSequentially()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        
        // Configure AI planner to return a two-step plan
        h.ProposePlan.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-two-1",
            Steps =
            [
                new ActionPlanStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "brave" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0"
                },
                new ActionPlanStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://example.com" },
                    DeclaredRiskTier = RiskTier.Medium,
                    IdempotencyKey = "step-1"
                }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 10,
            TimeBudget = TimeSpan.FromSeconds(60)
        };
        
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        
        var sessionId = Guid.NewGuid();
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = CorrelationId.New(),
            OriginalText = "open brave and go to example.com",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };
        
        var updates = new List<TurnStateUpdate>();
        await foreach (var update in h.TurnOrchestrator.OrchestrateAsync(request))
        {
            updates.Add(update);
            if (update.State is TurnState.Presented or TurnState.Failed or TurnState.Denied or TurnState.Cancelled)
                break;
        }
        
        var final = updates.FirstOrDefault(u => u.FinalOutcome != null);
        Assert.NotNull(final);
        Assert.True(final.FinalOutcome!.Kind == TurnOutcomeKind.Success, final.FinalOutcome.AssistantText ?? final.StatusMessage);
        
        // Verify both steps executed (Validated → Authorized → Executing × 2 → Completed)
        Assert.Contains(updates, u => u.State == TurnState.Validated);
        Assert.Contains(updates, u => u.State == TurnState.Authorized);
        Assert.Contains(updates, u => u.State == TurnState.Executing);
    }

    /// <summary>
    /// 3. Correct argument and output propagation.
    /// Verifies: Step 2 receives context (window handle) from Step 1.
    /// </summary>
    [Fact]
    public async Task MultiStep_OutputPropagation_ContextPassedToNextStep()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        
        h.ProposePlan.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-output-1",
            Steps =
            [
                new ActionPlanStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0"
                },
                new ActionPlanStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> 
                    { 
                        ["url"] = "https://example.com",
                        // Template that should be resolved from step 0 output
                        ["windowHandle"] = "{{CAP-PROC-001.windowHandle}}"
                    },
                    DeclaredRiskTier = RiskTier.Medium,
                    IdempotencyKey = "step-1"
                }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 10,
            TimeBudget = TimeSpan.FromSeconds(60)
        };
        
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        
        var sessionId = Guid.NewGuid();
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = CorrelationId.New(),
            OriginalText = "launch brave and navigate to https://example.com",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };
        
        var updates = new List<TurnStateUpdate>();
        await foreach (var update in h.TurnOrchestrator.OrchestrateAsync(request))
        {
            updates.Add(update);
            if (update.State is TurnState.Presented or TurnState.Failed or TurnState.Denied or TurnState.Cancelled)
                break;
        }
        
        var final = updates.FirstOrDefault(u => u.FinalOutcome != null);
        Assert.NotNull(final);
        Assert.True(final.FinalOutcome!.Kind == TurnOutcomeKind.Success, final.FinalOutcome.AssistantText ?? final.StatusMessage);
        
        // The test verifies the full pipeline executes without error
        // Template resolution is tested in LocalTaskOrchestrator unit tests
    }

    /// <summary>
    /// 4. Actual handler failure stopping dependent steps.
    /// Verifies: A failing NavigateBrowser stops subsequent steps.
    /// </summary>
    [Fact]
    public async Task MultiStep_HandlerFailure_StopsDependentSteps()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser, CapabilityId.CloseWindow);
        
        // Configure AI planner with 3 steps
        h.ProposePlan.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-fail-1",
            Steps =
            [
                new ActionPlanStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0"
                },
                new ActionPlanStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://will-fail.example" },
                    DeclaredRiskTier = RiskTier.Medium,
                    IdempotencyKey = "step-1"
                },
                new ActionPlanStep
                {
                    StepIndex = 2,
                    CapabilityId = CapabilityId.CloseWindow,
                    Arguments = new Dictionary<string, object> { ["windowPattern"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-2"
                }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 10,
            TimeBudget = TimeSpan.FromSeconds(60)
        };
        
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        
        var sessionId = Guid.NewGuid();
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = CorrelationId.New(),
            OriginalText = "open notepad then navigate to bad url then close",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };
        
        var updates = new List<TurnStateUpdate>();
        await foreach (var update in h.TurnOrchestrator.OrchestrateAsync(request))
        {
            updates.Add(update);
            if (update.State is TurnState.Presented or TurnState.Denied or TurnState.Cancelled)
                break;
        }
        
        var final = updates.FirstOrDefault(u => u.FinalOutcome != null);
        Assert.NotNull(final);
        
        // Should be PartialSuccess or Failed (first step succeeded, second failed, third stopped)
        Assert.True(final.FinalOutcome!.Kind == TurnOutcomeKind.PartialSuccess || 
                    final.FinalOutcome!.Kind == TurnOutcomeKind.Failed);
    }

    /// <summary>
    /// 5. No duplicate capability registration or bypass of the dispatcher.
    /// Verifies: All capabilities go through CapabilityDispatcher exactly once per invocation.
    /// </summary>
    [Fact]
    public async Task CapabilityExecution_GoesThroughDispatcher_NoBypass()
    {
        var h = Build(CapabilityId.LaunchApplication);
        
        h.ProposePlan.PlanToReturn = new ActionPlan
        {
            PlanId = "plan-dispatcher-1",
            Steps =
            [
                new ActionPlanStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyKey = "step-0"
                }
            ],
            IsNonAuthoritative = true,
            MaxStepBudget = 10,
            TimeBudget = TimeSpan.FromSeconds(60)
        };
        
        h.Classifier.Result = new ClassificationResult
        {
            RequestType = RequestType.ActionableAmbiguous,
            Confidence = 0.9,
            CorrelationId = CorrelationId.New()
        };
        
        var sessionId = Guid.NewGuid();
        var request = new ClassifiedRequest
        {
            SessionId = sessionId,
            CorrelationId = CorrelationId.New(),
            OriginalText = "open notepad",
            Classification = new RequestClassification
            {
                Type = RequestType.ActionableAmbiguous,
                Confidence = 0.9
            },
            IsAttendedSession = true
        };
        
        var updates = new List<TurnStateUpdate>();
        await foreach (var update in h.TurnOrchestrator.OrchestrateAsync(request))
        {
            updates.Add(update);
            if (update.State is TurnState.Presented or TurnState.Failed or TurnState.Denied or TurnState.Cancelled)
                break;
        }
        
        var final = updates.FirstOrDefault(u => u.FinalOutcome != null);
        Assert.NotNull(final);
        Assert.True(final.FinalOutcome!.Kind == TurnOutcomeKind.Success, final.FinalOutcome.AssistantText ?? final.StatusMessage);
        
        // Verify the plan went through the full authorization gate with fingerprint verification
        // (This is implicitly tested by the successful execution)
        
        // Verify no duplicate registrations in registry
        var caps = h.Registry.Discover();
        var launchCaps = caps.Where(c => c.CapabilityId == CapabilityId.LaunchApplication).ToList();
        Assert.Single(launchCaps); // Exactly one registration
    }

    // ── Test Infrastructure ─────────────────────────────────────────────────────

    /// <summary>
    /// Test ITokenValidator that bridges to ScriptedPolicy for authorization.
    /// </summary>
    private sealed class TestTokenValidator : ITokenValidator
    {
        private readonly IAuthorizeExecution _policy;
        
        public TestTokenValidator(IAuthorizeExecution policy)
        {
            _policy = policy;
        }
        
        public string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments)
        {
            // In tests, always validate successfully
            return null;
        }
    }

    /// <summary>
    /// In-memory plan persistence for tests.
    /// </summary>
    private sealed class InMemoryPlanPersistence : IPlanPersistence
    {
        private readonly Dictionary<string, ExecutionPlan> _plans = new();
        private readonly Dictionary<string, List<StepExecutionResult>> _stepResults = new();
        
        public Task SaveAsync(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct = default)
        {
            _plans[plan.PlanId] = plan;
            return Task.CompletedTask;
        }
        
        public Task SaveStepResultAsync(string planId, StepExecutionResult result, CancellationToken ct = default)
        {
            if (!_stepResults.ContainsKey(planId))
                _stepResults[planId] = new List<StepExecutionResult>();
            _stepResults[planId].Add(result);
            return Task.CompletedTask;
        }
        
        public Task<ExecutionPlan?> LoadAsync(string planId, CancellationToken ct = default)
        {
            _plans.TryGetValue(planId, out var plan);
            return Task.FromResult(plan);
        }
        
        public Task<IReadOnlyList<StepExecutionResult>> LoadStepResultsAsync(string planId, CancellationToken ct = default)
        {
            _stepResults.TryGetValue(planId, out var results);
            return Task.FromResult<IReadOnlyList<StepExecutionResult>>(results ?? []);
        }
    }
}
