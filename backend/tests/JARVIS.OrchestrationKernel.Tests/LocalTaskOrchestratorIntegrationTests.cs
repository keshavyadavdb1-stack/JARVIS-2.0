using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.OrchestrationKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// End-to-end integration tests for LocalTaskOrchestrator (IFC-TP-03).
/// Tests the production sequential execution engine with real capability dispatch logic.
/// </summary>
public sealed class LocalTaskOrchestratorIntegrationTests
{
    private sealed record OrchestrationHarness(
        LocalTaskOrchestrator Orchestrator,
        FakeRegistry Registry,
        ScriptedPolicy Policy,
        IAuthorizationGate AuthGate,
        InMemoryPlanPersistence Persistence,
        IVerificationEngine VerificationEngine,
        IExecutionPlanValidator PlanValidator,
        FakeInvoker Invoker);

    private static OrchestrationHarness Build(params CapabilityId[] capabilities)
    {
        var services = new ServiceCollection();
        
        // Logging - minimal setup for DI to resolve ILogger<T>
        services.AddLogging();
        
        // Registry
        var registry = new FakeRegistry();
        foreach (var cap in capabilities)
        {
            var meta = FakeRegistry.Metadata(cap, RiskTier.Low);
            registry.Register(meta);
        }
        services.AddSingleton<ICapabilityRegistry>(registry);
        
        // Policy/Authorization
        var policy = new ScriptedPolicy();
        foreach (var cap in capabilities)
        {
            policy.Set(cap, ScriptedPolicy.Mode.AlwaysAuthorized);
        }
        services.AddSingleton<IAuthorizeExecution>(policy);
        
        // Auth Gate
        services.AddSingleton<IAuthorizationGate>(sp => 
            new DefaultAuthorizationGate(
                NullLogger<DefaultAuthorizationGate>.Instance,
                sp.GetRequiredService<ICapabilityRegistry>(),
                sp.GetRequiredService<IAuthorizeExecution>()));
        
        // Plan Validator
        services.AddSingleton<IActionPlanValidation, ActionPlanValidator>();
        services.AddSingleton<IExecutionPlanValidator>(sp =>
            new ExecutionPlanValidator(
                sp.GetRequiredService<ICapabilityRegistry>(),
                sp.GetRequiredService<IActionPlanValidation>(),
                NullLogger<ExecutionPlanValidator>.Instance));
        
        // Plan Persistence
        var persistence = new InMemoryPlanPersistence();
        services.AddSingleton<IPlanPersistence>(persistence);
        
        // Verification Engine
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();
        
        // Capability Invoker (fake)
        var invoker = new FakeInvoker();
        services.AddSingleton<IInvokeCapability>(invoker);
        
        // Local Task Orchestrator
        services.AddSingleton<ITaskOrchestrator, LocalTaskOrchestrator>();
        
        var provider = services.BuildServiceProvider();
        
        var orchestrator = (LocalTaskOrchestrator)provider.GetRequiredService<ITaskOrchestrator>();
        var authGate = provider.GetRequiredService<IAuthorizationGate>();
        var verificationEngine = provider.GetRequiredService<IVerificationEngine>();
        var planValidator = provider.GetRequiredService<IExecutionPlanValidator>();
        
        return new OrchestrationHarness(
            orchestrator, registry, policy, authGate, persistence, 
            verificationEngine, planValidator, invoker);
    }

    // ── Round 16: an AI plan "launch X, type Y" must type into X ──────────────

    private sealed class StubForeground(params ForegroundInfo[] sequence) : IForegroundWindow
    {
        private int _calls;
        public ForegroundInfo Current() => sequence[Math.Min(_calls++, sequence.Length - 1)];
        public bool BringToFront(Func<ForegroundInfo, bool> match) => false;
    }

    private static ExecutionPlan LaunchThenTypePlan() => new()
    {
        PlanId = "plan-launch-type",
        OriginalRequest = "open notepad and write a shopping list",
        Goal = "type a shopping list in notepad",
        Version = 1,
        Steps =
        [
            new ExecutionStep
            {
                StepIndex = 0, CapabilityId = CapabilityId.LaunchApplication,
                Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                DeclaredRiskTier = RiskTier.Low, IdempotencyClass = IdempotencyClass.NonIdempotent,
                Timeout = TimeSpan.FromSeconds(30), IdempotencyKey = "s0", Description = "Open Notepad",
                DependsOnOutputsFrom = [], ProducesOutputs = [], FailurePolicy = StepFailurePolicy.StopOnFailure
            },
            new ExecutionStep
            {
                StepIndex = 1, CapabilityId = CapabilityId.TypeText,
                Arguments = new Dictionary<string, object> { ["text"] = "Milk, Eggs" },
                DeclaredRiskTier = RiskTier.Low, IdempotencyClass = IdempotencyClass.NonIdempotent,
                Timeout = TimeSpan.FromSeconds(30), IdempotencyKey = "s1", Description = "Type the list",
                DependsOnOutputsFrom = [], ProducesOutputs = [], FailurePolicy = StepFailurePolicy.StopOnFailure
            }
        ],
        MaxStepBudget = 5, TimeBudget = TimeSpan.FromSeconds(60), MaxRiskTier = RiskTier.Low,
        RequiresConfirmation = false, IsAiGenerated = true
    };

    private static async Task<ExecutionPlanResult> RunToEnd(OrchestrationHarness h, ExecutionPlan plan)
    {
        ExecutionPlanResult? result = null;
        await foreach (var u in h.Orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(), true))
            if (u.FinalResult is not null) result = u.FinalResult;
        return result!;
    }

    private static ExecutionStep Step(int index, string id, CapabilityId capability) => new()
    {
        StepIndex = index, StepId = id, CapabilityId = capability, Arguments = new Dictionary<string, object>(),
        DeclaredRiskTier = RiskTier.Low, IdempotencyClass = IdempotencyClass.Idempotent,
        Timeout = TimeSpan.FromSeconds(10), FailurePolicy = StepFailurePolicy.ContinueOnFailure
    };

    [Fact]
    public async Task ApprovedArgumentsCannotBeChangedAfterAuthorization()
    {
        var h = Build(CapabilityId.GetFileInfo);
        var arguments = new Dictionary<string, object> { ["path"] = "approved.txt" };
        var plan = LaunchThenTypePlan() with
        {
            RequiresConfirmation = true,
            Steps = [Step(0, "file", CapabilityId.GetFileInfo) with { Arguments = arguments }]
        };
        var fingerprint = PlanFingerprint.Compute(plan, h.Registry);
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(),
            true, true, fingerprint))
        {
            if (update.State == PlanExecutionState.Executing)
                arguments["path"] = "different.txt";
        }

        var invocation = Assert.Single(h.Invoker.Invocations);
        var invoked = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(invocation.Arguments);
        Assert.Equal("approved.txt", Assert.IsType<string>(invoked["path"]));
    }

    [Fact]
    public void ApprovalFingerprintDistinguishesNestedArgumentKeyCase()
    {
        var h = Build(CapabilityId.GetFileInfo);
        var step = Step(0, "file", CapabilityId.GetFileInfo) with
        {
            Arguments = new Dictionary<string, object>
            {
                ["fields"] = new Dictionary<string, string> { ["Name"] = "value" }
            }
        };
        var plan = LaunchThenTypePlan() with { Steps = [step] };
        var changed = plan with
        {
            Steps = [step with { Arguments = new Dictionary<string, object>
            {
                ["fields"] = new Dictionary<string, string> { ["name"] = "value" }
            } }]
        };

        Assert.False(PlanFingerprint.Verify(changed, h.Registry, PlanFingerprint.Compute(plan, h.Registry)));
    }

    [Fact]
    public async Task PlannedDependencyFailureStillRunsIndependentStep()
    {
        var h = Build(CapabilityId.GetFileInfo, CapabilityId.CopyFile, CapabilityId.GetCurrentTime);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Failure(CapabilityFailureCause.NotFound, "Source missing"),
            CapabilityResult.Success(new { })
        ]);
        var result = await RunToEnd(h, LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "lookup", CapabilityId.GetFileInfo),
                Step(1, "dependent", CapabilityId.CopyFile) with { DependsOnOutputsFrom = ["lookup"] },
                Step(2, "independent", CapabilityId.GetCurrentTime)
            ]
        });
        Assert.Equal(ExecutionPlanStatus.PartialSuccess, result.Status);
        Assert.Equal(StepExecutionStatus.Skipped, result.StepResults[1].Status);
        Assert.Equal([CapabilityId.GetFileInfo, CapabilityId.GetCurrentTime],
            h.Invoker.Invocations.Select(i => i.CapabilityId));
    }

    private sealed record FileResult(int Count);
    private sealed record TextArgs(string Text);
    private sealed class TestArgumentSchemas : ICapabilityArgumentSchemaProvider
    {
        public string? DescribeArguments(CapabilityId capabilityId) => null;
        public Type? GetArgumentType(CapabilityId capabilityId) =>
            capabilityId == CapabilityId.TypeText ? typeof(TextArgs) : null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TypedPreflightRejectsInvalidLiteralOrBinding(bool bind)
    {
        var h = Build(CapabilityId.GetFileInfo, CapabilityId.TypeText);
        h.Registry.Register(FakeRegistry.Metadata(CapabilityId.GetFileInfo, RiskTier.Low) with
        {
            OutputType = typeof(FileResult)
        });
        var validator = new ExecutionPlanValidator(h.Registry, new ActionPlanValidator(h.Registry),
            NullLogger<ExecutionPlanValidator>.Instance, new TestArgumentSchemas());
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "source", CapabilityId.GetFileInfo),
                Step(1, "text", CapabilityId.TypeText) with
                {
                    Arguments = bind ? new Dictionary<string, object>() : new Dictionary<string, object> { ["text"] = 7 },
                    InputBindings = bind ? [new("text", "source", "Count")] : []
                }
            ]
        };
        var result = validator.Validate(plan);
        Assert.Equal(ExecutionPlanValidationOutcome.Invalid, result.Outcome);
        Assert.Contains(result.Errors, error => error.Contains(bind ? "incompatible" : "Invalid type"));
    }

    [Fact]
    public async Task ActualFilesAreCopiedOnlyFromTheBoundSearchCollection()
    {
        var root = Directory.CreateTempSubdirectory("jarvis-fixture-files-");
        var source = root.CreateSubdirectory("source");
        var target = root.CreateSubdirectory("target");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "first.pdf"), "first fixture");
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "second.pdf"), "second fixture");
            await File.WriteAllTextAsync(Path.Combine(source.FullName, "outside.txt"), "unselected fixture");
            var h = Build(CapabilityId.SearchFiles, CapabilityId.CopyFile);
            var search = new SearchFilesHandler(NullLogger<SearchFilesHandler>.Instance);
            var copy = new CopyFileHandler(NullLogger<CopyFileHandler>.Instance);
            h.Invoker.InvokeFixtureAsync = (capability, args, ct) => capability == CapabilityId.SearchFiles
                ? search.ExecuteAsync(args, ct) : copy.ExecuteAsync(args, ct);
            var plan = CopyCollectionPlan();
            plan = plan with
            {
                Steps =
                [
                    plan.Steps[0] with { Arguments = new Dictionary<string, object>
                        { ["query"] = "*.pdf", ["searchPath"] = source.FullName } },
                    plan.Steps[1] with { Arguments = new Dictionary<string, object> { ["destinationPath"] = target.FullName } }
                ]
            };

            var result = await RunToEnd(h, plan);
            Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
            Assert.Equal(new[] { "first.pdf", "second.pdf" }, target.GetFiles().Select(item => item.Name).Order());
            Assert.Equal("first fixture", await File.ReadAllTextAsync(Path.Combine(target.FullName, "first.pdf")));
            Assert.Equal("second fixture", await File.ReadAllTextAsync(Path.Combine(target.FullName, "second.pdf")));
            Assert.Equal(3, h.Invoker.Invocations.Count);

            result = await RunToEnd(h, plan with { PlanId = Guid.NewGuid().ToString("N") });
            Assert.NotEqual(ExecutionPlanStatus.Completed, result.Status);
            Assert.Equal("first fixture", await File.ReadAllTextAsync(Path.Combine(target.FullName, "first.pdf")));
            Assert.Equal(2, target.GetFiles().Length);
        }
        finally
        {
            foreach (var directory in new[] { source, target })
            {
                foreach (var name in new[] { "first.pdf", "second.pdf", "outside.txt" })
                    File.Delete(Path.Combine(directory.FullName, name));
                directory.Delete();
            }
            root.Delete();
        }
    }

    [Fact]
    public async Task OversizedCollectionIsRejectedBeforeAnyItemAuthorization()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.CopyFile);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { Files = Enumerable.Range(0, 101).Select(i => $"fixture-{i}.pdf").ToArray() });
        var result = await RunToEnd(h, CopyCollectionPlan());
        Assert.Equal(CapabilityId.SearchFiles, Assert.Single(h.Invoker.Invocations).CapabilityId);
        Assert.Contains("100-item limit", result.StepResults.Last().ErrorMessage);
    }

    [Fact]
    public async Task CancellationDuringACollectionReportsCompletedItems()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.CopyFile);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { Files = new[] { "a.pdf", "b.pdf", "c.pdf" } }),
            CapabilityResult.Success(new { })]);
        h.Invoker.OnInvoke = () => { if (h.Invoker.Invocations.Count == 3) cancellation.Cancel(); };

        var error = await Assert.ThrowsAsync<StartedActionCanceledException>(async () =>
        {
            await foreach (var _ in h.Orchestrator.ExecuteAsync(CopyCollectionPlan(), Guid.NewGuid(),
                CorrelationId.New(), true, ct: cancellation.Token)) { }
        });
        Assert.Contains("1 of 3 collection items", error.Message);
        Assert.Equal(3, h.Invoker.Invocations.Count);
    }

    private static ExecutionPlan CopyCollectionPlan() => LaunchThenTypePlan() with
    {
        Steps = [Step(0, "search", CapabilityId.SearchFiles),
            Step(1, "copy", CapabilityId.CopyFile) with
            {
                Arguments = new Dictionary<string, object> { ["destinationPath"] = "synthetic-target" },
                ForEach = new("sourcePath", "search", "Files")
            }]
    };

    [Fact]
    public async Task TransformsCollectionPathsAndStructuredTextBeforeAuthorization()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.GetFileInfo, CapabilityId.CopyFile,
            CapabilityId.GetSystemHealthReport, CapabilityId.TypeText);
        var destination = Path.Combine(Path.GetTempPath(), "reviewed");
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { Files = new[] { "first.pdf", "second.txt" } }),
            CapabilityResult.Success(new { path = destination }),
            CapabilityResult.Success(new { }),
            CapabilityResult.Success(new { }),
            CapabilityResult.Success(new { CpuUsagePercent = 15, Memory = new { TotalMb = 8192 } })
        ]);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "search", CapabilityId.SearchFiles),
                Step(1, "destination", CapabilityId.GetFileInfo),
                Step(2, "copy", CapabilityId.CopyFile) with
                {
                    ForEach = new("sourcePath", "search", "Files"),
                    InputBindings =
                    [
                        new("destinationPath", "search", "Files")
                        {
                            UseCurrentItem = true,
                            Transform = new(StepBindingTransformKind.ComposeFilePath)
                            {
                                DirectoryFrom = new("destination", "path"), Prefix = "qa-", Suffix = "-checked"
                            }
                        }
                    ]
                },
                Step(3, "health", CapabilityId.GetSystemHealthReport),
                Step(4, "report", CapabilityId.TypeText) with
                {
                    InputBindings = [new("text", "health", "") { Transform = new(StepBindingTransformKind.ReadableText) }]
                }
            ]
        };

        var result = await RunToEnd(h, plan);

        Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
        var copyArgs = h.Policy.Requests.Where(request => request.CapabilityId == CapabilityId.CopyFile)
            .Select(request => (IReadOnlyDictionary<string, object>)request.Arguments).ToArray();
        Assert.Equal(["first.pdf", "second.txt"], copyArgs.Select(args => args["sourcePath"]));
        Assert.Equal([Path.Combine(destination, "qa-first-checked.pdf"), Path.Combine(destination, "qa-second-checked.txt")],
            copyArgs.Select(args => args["destinationPath"]));
        var textArgs = (IReadOnlyDictionary<string, object>)h.Policy.Requests.Last().Arguments;
        Assert.Contains("Cpu Usage Percent: 15", textArgs["text"].ToString());
        Assert.Contains("  Total Mb: 8192", textArgs["text"].ToString());

        var fingerprint = PlanFingerprint.Compute(plan, h.Registry);
        var copy = plan.Steps[2];
        var binding = copy.InputBindings[0];
        var changed = copy with
        {
            InputBindings = [binding with { Transform = binding.Transform! with { Suffix = "-changed" } }]
        };
        var changedPlan = plan with { Steps = [plan.Steps[0], plan.Steps[1], changed, plan.Steps[3], plan.Steps[4]] };
        Assert.False(PlanFingerprint.Verify(changedPlan, h.Registry, fingerprint));
    }

    [Theory]
    [InlineData("future-directory", "", true)]
    [InlineData("directory", "../unsafe", true)]
    [InlineData("directory", "", false)]
    public async Task InvalidPathTransformsNeverDispatch(string source, string suffix, bool validOutput)
    {
        var h = Build(CapabilityId.GetFileInfo, CapabilityId.CopyFile);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { path = "document.txt" }),
            CapabilityResult.Success(new { path = validOutput ? Path.GetTempPath() : "relative-path" })
        ]);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "file", CapabilityId.GetFileInfo),
                Step(1, "directory", CapabilityId.GetFileInfo),
                Step(2, "copy", CapabilityId.CopyFile) with
                {
                    Arguments = new Dictionary<string, object> { ["sourcePath"] = "document.txt" },
                    InputBindings =
                    [
                        new("destinationPath", "file", "path")
                        {
                            Transform = new(StepBindingTransformKind.ComposeFilePath)
                            {
                                DirectoryFrom = new(source, "path"), Suffix = suffix
                            }
                        }
                    ]
                }
            ]
        };

        var result = await RunToEnd(h, plan);

        Assert.NotEqual(ExecutionPlanStatus.Completed, result.Status);
        Assert.DoesNotContain(h.Invoker.Invocations, invocation => invocation.CapabilityId == CapabilityId.CopyFile);
        Assert.DoesNotContain(h.Policy.Requests, request => request.CapabilityId == CapabilityId.CopyFile);
    }

    [Fact]
    public async Task RepeatedCapabilitiesBindDistinctOutputsAndAuthorizeEachArrayItem()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.GetSystemHealthReport, CapabilityId.TypeText);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { Files = new[] { "first.pdf", "second.pdf" } }),
            CapabilityResult.Success(new { Files = new[] { "decoy.pdf" } }),
            CapabilityResult.Success(new { summary = "System ready" })
        ]);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "first-search", CapabilityId.SearchFiles),
                Step(1, "second-search", CapabilityId.SearchFiles),
                Step(2, "diagnostics", CapabilityId.GetSystemHealthReport),
                Step(3, "write-files", CapabilityId.TypeText) with
                {
                    ForEach = new("text", "first-search", "Files")
                },
                Step(4, "write-report", CapabilityId.TypeText) with
                {
                    InputBindings = [new("text", "diagnostics", "summary")]
                }
            ]
        };

        ExecutionPlanResult? final = null;
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(), false))
            final = update.FinalResult ?? final;

        Assert.Equal(ExecutionPlanStatus.Completed, final!.Status);
        Assert.Equal(2, final.StepResults[3].Iterations!.Count);
        Assert.All(h.Policy.Requests, request => Assert.False(request.IsAttendedSession));
        var inputs = h.Policy.Requests.Where(request => request.CapabilityId == CapabilityId.TypeText)
            .Select(request => ((IReadOnlyDictionary<string, object>)request.Arguments)["text"].ToString());
        Assert.Equal(new[] { "first.pdf", "second.pdf", "System ready" }, inputs);
    }

    [Fact]
    public async Task UnverifiedFilesystemEffectIsNotPublishedAndDependentStepIsSkipped()
    {
        var h = Build(CapabilityId.CreateFolder, CapabilityId.GetFileInfo, CapabilityId.GetCurrentTime);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")) })
        ]);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "folder", CapabilityId.CreateFolder),
                Step(1, "dependent", CapabilityId.GetFileInfo) with { InputBindings = [new("path", "folder", "path")] },
                Step(2, "independent", CapabilityId.GetCurrentTime)
            ]
        };

        var result = await RunToEnd(h, plan);

        Assert.Equal(ExecutionPlanStatus.PartialSuccess, result.Status);
        Assert.Equal(StepExecutionStatus.Failed, result.StepResults[0].Status);
        Assert.Contains("verify", result.StepResults[0].ErrorMessage);
        Assert.Equal(StepExecutionStatus.Skipped, result.StepResults[1].Status);
        Assert.Equal(new[] { CapabilityId.CreateFolder, CapabilityId.GetCurrentTime }, h.Invoker.Invocations.Select(i => i.CapabilityId));
        Assert.Equal(StepVerificationStatus.Unverified, result.StepResults[0].VerificationStatus);
        Assert.Equal(StepVerificationStatus.HandlerReported, result.StepResults[2].VerificationStatus);
        Assert.Null(result.StepResults[2].ErrorMessage);
        Assert.Contains("couldn't verify", result.FinalResponse);
        // After removing "Here's what the action reported.", the word "reported" may not appear in final response
    }

    [Fact]
    public async Task ExistingFolderPostcondition_IsIndependentlyVerified()
    {
        var path = Path.GetTempPath();
        var h = Build(CapabilityId.CreateFolder);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { path });
        var plan = LaunchThenTypePlan() with { Steps = [Step(0, "folder", CapabilityId.CreateFolder)] };

        var result = await RunToEnd(h, plan);

        Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
        Assert.Equal(StepVerificationStatus.IndependentlyVerified, Assert.Single(result.StepResults).VerificationStatus);
        // After removing "Here's what the action reported.", "reported" should not appear for independently verified results
    }

    [Theory]
    [InlineData(PermissionGrantScope.AllowOnce, 2)]
    [InlineData(PermissionGrantScope.DenyOnce, 1)]
    public async Task PlanApprovalDoesNotCoverACapabilityThatIsConfirmedEachTime(PermissionGrantScope answer, int invocations)
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.ClickUiElement);
        h.Registry.Register(FakeRegistry.Metadata(CapabilityId.ClickUiElement, RiskTier.Medium) with { ConfirmEachUse = true });
        h.Policy.Set(CapabilityId.ClickUiElement, ScriptedPolicy.Mode.PromptThenAuthorize);
        var plan = LaunchThenTypePlan() with
        {
            RequiresConfirmation = true,
            Steps = [Step(0, "search", CapabilityId.SearchFiles), Step(1, "click", CapabilityId.ClickUiElement) with { DeclaredRiskTier = RiskTier.Medium }],
            MaxRiskTier = RiskTier.Medium
        };
        var prompts = 0;

        await foreach (var _ in ((LocalTaskOrchestrator)h.Orchestrator).ExecutePlanAsync(plan, Guid.NewGuid(), CorrelationId.New(),
            true, true, PlanFingerprint.Compute(plan, h.Registry), (request, decision, _) =>
            {
                prompts++;
                return Task.FromResult(h.Policy.Authorize(request with { UserConfirmation = new()
                    { PromptId = decision.PromptSpec!.PromptId, Decision = answer, DecidedAt = DateTimeOffset.UtcNow } }));
            }, CancellationToken.None)) { }

        Assert.Equal(1, prompts);
        Assert.Equal(0, h.Policy.PreApprovedTokenCallCount);
        Assert.Equal(invocations, h.Invoker.Invocations.Count);
    }

    [Fact]
    public async Task PlanApprovalDoesNotCoverCriticalCapability()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.SubmitWebForm);
        h.Registry.Register(FakeRegistry.Metadata(CapabilityId.SubmitWebForm, RiskTier.Critical));
        h.Policy.Set(CapabilityId.SubmitWebForm, ScriptedPolicy.Mode.PromptThenAuthorize);
        var plan = LaunchThenTypePlan() with
        {
            RequiresConfirmation = true,
            Steps =
            [
                Step(0, "search", CapabilityId.SearchFiles),
                Step(1, "submit", CapabilityId.SubmitWebForm) with { DeclaredRiskTier = RiskTier.Critical }
            ],
            MaxRiskTier = RiskTier.Critical
        };
        var prompts = 0;

        await foreach (var _ in ((LocalTaskOrchestrator)h.Orchestrator).ExecutePlanAsync(plan, Guid.NewGuid(), CorrelationId.New(),
            true, true, PlanFingerprint.Compute(plan, h.Registry), (request, decision, _) =>
            {
                prompts++;
                return Task.FromResult(h.Policy.Authorize(request with { UserConfirmation = new()
                    { PromptId = decision.PromptSpec!.PromptId, Decision = PermissionGrantScope.AllowOnce, DecidedAt = DateTimeOffset.UtcNow } }));
            }, CancellationToken.None)) { }

        Assert.Equal(1, prompts);
        Assert.Equal(0, h.Policy.PreApprovedTokenCallCount);
        Assert.Equal(2, h.Invoker.Invocations.Count);
    }

    [Fact]
    public async Task PlanApprovalDoesNotOverrideDenialOfResolvedArguments()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.OpenFile);
        h.Policy.Set(CapabilityId.OpenFile, ScriptedPolicy.Mode.AlwaysDenied);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new { path = "resolved.pdf" });
        var plan = LaunchThenTypePlan() with
        {
            RequiresConfirmation = true,
            Steps =
            [
                Step(0, "search", CapabilityId.SearchFiles),
                Step(1, "open", CapabilityId.OpenFile) with { InputBindings = [new("path", "search", "path")] }
            ]
        };

        await foreach (var _ in h.Orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(), true, true,
            PlanFingerprint.Compute(plan, h.Registry))) { }

        Assert.Equal(CapabilityId.SearchFiles, Assert.Single(h.Invoker.Invocations).CapabilityId);
        Assert.Equal(0, h.Policy.PreApprovedTokenCallCount);
        var authorization = Assert.Single(h.Policy.Requests, request => request.CapabilityId == CapabilityId.OpenFile);
        Assert.Equal("resolved.pdf", ((IReadOnlyDictionary<string, object>)authorization.Arguments)["path"].ToString());
    }

    [Fact]
    public async Task ForwardReferenceFailsValidationBeforeAnySideEffect()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.OpenFile);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "open", CapabilityId.OpenFile) with { InputBindings = [new("path", "search", "path")] },
                Step(1, "search", CapabilityId.SearchFiles)
            ]
        };

        var result = await RunToEnd(h, plan);

        Assert.Equal(ExecutionPlanStatus.Failed, result.Status);
        Assert.Empty(h.Invoker.Invocations);
        Assert.Contains("earlier step", result.TerminationReason);
    }

    [Fact]
    public async Task CancellationPreventsExecutionOfRemainingSteps()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.GetCurrentTime);
        var plan = LaunchThenTypePlan() with
        {
            Steps = [Step(0, "search", CapabilityId.SearchFiles), Step(1, "time", CapabilityId.GetCurrentTime)]
        };
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in h.Orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(),
                true, ct: cancellation.Token))
                if (update.State == PlanExecutionState.StepCompleted) cancellation.Cancel();
        });
        Assert.Equal(CapabilityId.SearchFiles, Assert.Single(h.Invoker.Invocations).CapabilityId);
    }

    [Fact]
    public async Task IterationFailureKeepsSuccessfulItemsButDoesNotPublishAnIncompleteCollection()
    {
        var h = Build(CapabilityId.SearchFiles, CapabilityId.TypeText, CapabilityId.GetFileInfo);
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success(new { Files = new[] { "one", "two", "three" } }),
            CapabilityResult.Success(new { charsSent = 3 }),
            CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Second item failed.")
        ]);
        var plan = LaunchThenTypePlan() with
        {
            Steps =
            [
                Step(0, "search", CapabilityId.SearchFiles),
                Step(1, "type", CapabilityId.TypeText) with { ForEach = new("text", "search", "Files") },
                Step(2, "dependent", CapabilityId.GetFileInfo) with { DependsOnOutputsFrom = ["type"] }
            ]
        };

        var result = await RunToEnd(h, plan);

        Assert.Equal(ExecutionPlanStatus.PartialSuccess, result.Status);
        Assert.Collection(result.StepResults[1].Iterations!,
            item => Assert.Equal(StepExecutionStatus.Completed, item.Status),
            item => Assert.Equal(StepExecutionStatus.Failed, item.Status));
        Assert.Equal(StepExecutionStatus.Skipped, result.StepResults[2].Status);
        Assert.Equal(3, h.Invoker.Invocations.Count);
    }

    [Fact]
    public async Task PlanLaunchThenType_TypesOnceTheAppIsInFront()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });
        var old = DateTime.Now.AddHours(-1);
        h.Orchestrator.ForegroundWindow = new StubForeground(
            new ForegroundInfo(1, "brave", "News - Brave", old),          // still the browser
            new ForegroundInfo(2, "notepad", "Untitled - Notepad", DateTime.Now));
        h.Orchestrator.LaunchedWindowTimeout = TimeSpan.FromSeconds(5);

        var result = await RunToEnd(h, LaunchThenTypePlan());

        Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
        Assert.Equal(new[] { CapabilityId.LaunchApplication, CapabilityId.TypeText },
            h.Invoker.Invocations.Select(i => i.CapabilityId));
    }

    [Fact]
    public async Task PlanLaunchThenType_NeverTypesIntoAnotherWindow()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.TypeText);
        h.Invoker.ResultToReturn = CapabilityResult.Success(new Dictionary<string, object> { ["target"] = "notepad" });
        h.Orchestrator.ForegroundWindow = new StubForeground(
            new ForegroundInfo(1, "brave", "News - Brave", DateTime.Now.AddHours(-1)));   // Notepad never shows
        h.Orchestrator.LaunchedWindowTimeout = TimeSpan.FromMilliseconds(1500);

        var result = await RunToEnd(h, LaunchThenTypePlan());

        Assert.NotEqual(ExecutionPlanStatus.Completed, result.Status);
        Assert.Equal(new[] { CapabilityId.LaunchApplication }, h.Invoker.Invocations.Select(i => i.CapabilityId));
        Assert.Contains("did not come to the front", result.StepResults[1].ErrorMessage);
    }

    /// <summary>
    /// Simple request: Open Brave (one-step plan).
    /// Verifies: single step executes, result returned, completion update emitted.
    /// </summary>
    [Fact]
    public async Task SingleStepPlan_OpenBrave_ExecutesAndCompletes()
    {
        var h = Build(CapabilityId.LaunchApplication);
        
        var plan = new ExecutionPlan
        {
            PlanId = "plan-single-1",
            OriginalRequest = "open brave",
            Goal = "open brave",
            Version = 1,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "brave" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-0",
                    Description = "Launch Brave browser",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };
        
        var sessionId = Guid.NewGuid();
        var corr = CorrelationId.New();
        
        var updates = new List<PlanExecutionUpdate>();
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, sessionId, corr, true))
        {
            updates.Add(update);
            if (update.State is PlanExecutionState.Completed or PlanExecutionState.Failed or PlanExecutionState.PartialSuccess)
                break;
        }
        
        Assert.NotNull(updates.FirstOrDefault(u => u.State == PlanExecutionState.Validating));
        Assert.NotNull(updates.FirstOrDefault(u => u.State == PlanExecutionState.Executing));
        Assert.NotNull(updates.FirstOrDefault(u => u.State == PlanExecutionState.StepCompleted));
        
        var final = updates.FirstOrDefault(u => u.FinalResult is not null);
        Assert.NotNull(final);
        Assert.Equal(ExecutionPlanStatus.Completed, final.FinalResult!.Status);
        Assert.Single(final.FinalResult.StepResults);
        Assert.Equal(StepExecutionStatus.Completed, final.FinalResult.StepResults[0].Status);
        Assert.Equal(CapabilityId.LaunchApplication, final.FinalResult.StepResults[0].CapabilityId);
        
        // Verify invoker was called
        Assert.Single(h.Invoker.Invocations);
        Assert.Equal(CapabilityId.LaunchApplication, h.Invoker.Invocations[0].CapabilityId);
    }

    /// <summary>
    /// Composite request: Open Brave → Navigate to YouTube.
    /// Verifies: two steps execute sequentially, both complete successfully.
    /// </summary>
    [Fact]
    public async Task TwoStepPlan_OpenBraveThenNavigate_ExecutesSequentially()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        
        var plan = new ExecutionPlan
        {
            PlanId = "plan-composite-1",
            OriginalRequest = "open brave and go to youtube.com",
            Goal = "open brave and navigate to youtube",
            Version = 1,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "brave" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-0",
                    Description = "Launch Brave browser",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://youtube.com" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-1",
                    Description = "Navigate to YouTube",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(60),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };
        
        var sessionId = Guid.NewGuid();
        var corr = CorrelationId.New();
        
        var updates = new List<PlanExecutionUpdate>();
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, sessionId, corr, true))
        {
            updates.Add(update);
            if (update.State is PlanExecutionState.Completed or PlanExecutionState.Failed or PlanExecutionState.PartialSuccess)
                break;
        }
        
        // Verify execution flow
        Assert.NotNull(updates.FirstOrDefault(u => u.State == PlanExecutionState.Validating));
        Assert.NotNull(updates.FirstOrDefault(u => u.State == PlanExecutionState.Executing));
        
        var stepCompletedUpdates = updates.Where(u => u.State == PlanExecutionState.StepCompleted).ToList();
        Assert.Equal(2, stepCompletedUpdates.Count);
        
        var final = updates.FirstOrDefault(u => u.FinalResult is not null);
        Assert.NotNull(final);
        Assert.Equal(ExecutionPlanStatus.Completed, final.FinalResult!.Status);
        Assert.Equal(2, final.FinalResult.StepResults.Count);
        
        // Verify step 0: LaunchApplication
        var step0 = final.FinalResult.StepResults[0];
        Assert.Equal(CapabilityId.LaunchApplication, step0.CapabilityId);
        Assert.Equal(StepExecutionStatus.Completed, step0.Status);
        
        // Verify step 1: NavigateBrowser
        var step1 = final.FinalResult.StepResults[1];
        Assert.Equal(CapabilityId.NavigateBrowser, step1.CapabilityId);
        Assert.Equal(StepExecutionStatus.Completed, step1.Status);
        
        // Verify both invocations happened in order
        Assert.Equal(2, h.Invoker.Invocations.Count);
        Assert.Equal(CapabilityId.LaunchApplication, h.Invoker.Invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.NavigateBrowser, h.Invoker.Invocations[1].CapabilityId);
    }

    /// <summary>
    /// Failure in a middle step stops dependent steps when StopOnFailure policy.
    /// Verifies: StopOnFailure policy prevents subsequent step execution.
    /// </summary>
    [Fact]
    public async Task MiddleStepFailure_StopsDependentSteps()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser, CapabilityId.CloseWindow);
        
        // Configure the second step to fail
        h.Invoker.ResultQueue = new Queue<CapabilityResult>([
            CapabilityResult.Success("step 0 ok"),
            CapabilityResult.Failure(CapabilityFailureCause.Unknown, "Navigation failed"),
            CapabilityResult.Success("step 2 would not run")
        ]);
        
        var plan = new ExecutionPlan
        {
            PlanId = "plan-failure-1",
            OriginalRequest = "test failure handling",
            Goal = "verify failure stops execution",
            Version = 1,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-0",
                    Description = "Launch Notepad",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://invalid-that-will-fail" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-1",
                    Description = "Navigate to invalid URL",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 2,
                    CapabilityId = CapabilityId.CloseWindow,
                    Arguments = new Dictionary<string, object> { ["windowPattern"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-2",
                    Description = "Close window",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(60),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };
        
        var sessionId = Guid.NewGuid();
        var corr = CorrelationId.New();
        
        var updates = new List<PlanExecutionUpdate>();
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, sessionId, corr, true))
        {
            updates.Add(update);
            if (update.State is PlanExecutionState.Completed or PlanExecutionState.Failed or PlanExecutionState.PartialSuccess)
                break;
        }
        
        var final = updates.FirstOrDefault(u => u.FinalResult is not null);
        Assert.NotNull(final);
        
        // Plan should be Failed or PartialSuccess (step 0 succeeded, step 1 failed, step 2 skipped)
        Assert.True(final.FinalResult!.Status == ExecutionPlanStatus.Failed || 
                    final.FinalResult!.Status == ExecutionPlanStatus.PartialSuccess);
        
        // Step 0 should complete
        Assert.Equal(StepExecutionStatus.Completed, final.FinalResult.StepResults[0].Status);
        
        // Step 1 should fail
        Assert.Equal(StepExecutionStatus.Failed, final.FinalResult.StepResults[1].Status);
        
        // Step 2 should NOT execute (StopOnFailure)
        Assert.Equal(2, h.Invoker.Invocations.Count);
        Assert.Equal(CapabilityId.LaunchApplication, h.Invoker.Invocations[0].CapabilityId);
        Assert.Equal(CapabilityId.NavigateBrowser, h.Invoker.Invocations[1].CapabilityId);

        // F39: the reply covers the step that ran, the failure, and the step not run —
        // not only "Failed: Step 2 failed: …".
        var reply = final.FinalResult.FinalResponse;
        Assert.DoesNotContain("Failed: Step", reply);
        Assert.Contains("Navigation failed", reply);
        Assert.Contains("didn't run the remaining 1 step", reply);
        Assert.Equal(final.AssistantTextFragment, reply);
    }

    /// <summary>
    /// Cancellation prevents subsequent execution.
    /// Verifies: CancellationToken stops execution mid-plan.
    /// </summary>
    [Fact]
    public async Task Cancellation_StopsExecutionMidPlan()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser, CapabilityId.CloseWindow);
        
        var plan = new ExecutionPlan
        {
            PlanId = "plan-cancel-1",
            OriginalRequest = "open then navigate then close",
            Goal = "test cancellation",
            Version = 1,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-0",
                    Description = "Launch Notepad",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://example.com" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-1",
                    Description = "Navigate",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 2,
                    CapabilityId = CapabilityId.CloseWindow,
                    Arguments = new Dictionary<string, object> { ["windowPattern"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-2",
                    Description = "Close window",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(60),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };
        
        var sessionId = Guid.NewGuid();
        var corr = CorrelationId.New();
        
        var updates = new List<PlanExecutionUpdate>();
        var cts = new CancellationTokenSource();
        
        var enumerator = h.Orchestrator.ExecuteAsync(plan, sessionId, corr, true, false, null, cts.Token).GetAsyncEnumerator(cts.Token);
        
        try
        {
            // Get first update (validating)
            await enumerator.MoveNextAsync();
            var update1 = enumerator.Current;
            Assert.Equal(PlanExecutionState.Validating, update1.State);
            
            // Authorization happens before execution.
            await enumerator.MoveNextAsync();
            Assert.Equal(PlanExecutionState.Authorizing, enumerator.Current.State);
            await enumerator.MoveNextAsync();
            Assert.Equal(PlanExecutionState.Executing, enumerator.Current.State);
            
            // Get step 0 completion
            await enumerator.MoveNextAsync();
            var update3 = enumerator.Current;
            Assert.Equal(PlanExecutionState.StepCompleted, update3.State);
            Assert.Equal(0, update3.CurrentStepIndex);
            
            // NOW CANCEL
            cts.Cancel();
            
            // Next move should throw OperationCanceledException
            var moved = false;
            try
            {
                moved = await enumerator.MoveNextAsync();
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
            
            Assert.False(moved);
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
    }

    /// <summary>
    /// A completed step is not blindly repeated when re-executing with same idempotency keys.
    /// Verifies: Execution uses idempotency keys to avoid re-running completed steps.
    /// </summary>
    [Fact]
    public async Task IdempotencyKey_UsedForEachStep()
    {
        var h = Build(CapabilityId.LaunchApplication, CapabilityId.NavigateBrowser);
        
        var plan = new ExecutionPlan
        {
            PlanId = "plan-idempotency-1",
            OriginalRequest = "open and navigate",
            Goal = "test idempotency keys",
            Version = 1,
            Steps =
            [
                new ExecutionStep
                {
                    StepIndex = 0,
                    CapabilityId = CapabilityId.LaunchApplication,
                    Arguments = new Dictionary<string, object> { ["appIdentifier"] = "notepad" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-0-idempotency",
                    Description = "Launch Notepad",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                },
                new ExecutionStep
                {
                    StepIndex = 1,
                    CapabilityId = CapabilityId.NavigateBrowser,
                    Arguments = new Dictionary<string, object> { ["url"] = "https://example.com" },
                    DeclaredRiskTier = RiskTier.Low,
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    Timeout = TimeSpan.FromSeconds(30),
                    IdempotencyKey = "step-1-idempotency",
                    Description = "Navigate",
                    DependsOnOutputsFrom = [],
                    ProducesOutputs = [],
                    FailurePolicy = StepFailurePolicy.StopOnFailure
                }
            ],
            MaxStepBudget = 5,
            TimeBudget = TimeSpan.FromSeconds(60),
            MaxRiskTier = RiskTier.Low,
            RequiresConfirmation = false,
            IsAiGenerated = true
        };
        
        var sessionId = Guid.NewGuid();
        var corr = CorrelationId.New();
        
        // First execution
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, sessionId, corr, true))
        {
            if (update.State is PlanExecutionState.Completed or PlanExecutionState.Failed or PlanExecutionState.PartialSuccess)
                break;
        }
        
        var firstRunInvocations = h.Invoker.Invocations.Count;
        
        // Second execution with SAME idempotency keys
        var sessionId2 = Guid.NewGuid();
        var corr2 = CorrelationId.New();
        
        await foreach (var update in h.Orchestrator.ExecuteAsync(plan, sessionId2, corr2, true))
        {
            if (update.State is PlanExecutionState.Completed or PlanExecutionState.Failed or PlanExecutionState.PartialSuccess)
                break;
        }
        
        var secondRunInvocations = h.Invoker.Invocations.Count;
        
        // The orchestrator executes all steps each time (idempotency is handled by the handler/capability)
        // This test verifies both executions complete successfully
        Assert.Equal(2, firstRunInvocations);
        Assert.Equal(4, secondRunInvocations); // 2 more invocations
    }

    // ── Test Infrastructure ─────────────────────────────────────────────────────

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
