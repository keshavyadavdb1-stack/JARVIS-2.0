using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.WorkflowRuntime;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.WorkflowRuntime.Tests;

public sealed class WorkflowExecutionEngineTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-wf-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    private static CapabilityId Cap => CapabilityId.CreateReminder;

    private WorkflowExecutionEngine Engine(
        ScriptedPolicy policy, ScriptedInvoker invoker, InMemoryWorkflowDefinitionCatalog catalog)
    {
        catalog.Register(new WorkflowDefinition
        {
            DefinitionId = "wf.demo",
            DisplayName = "demo",
            Steps =
            [
                new WorkflowStepDefinition { CapabilityId = Cap, Arguments = new { n = 1 }, Description = "step-0" },
                new WorkflowStepDefinition { CapabilityId = Cap, Arguments = new { n = 2 }, Description = "step-1" }
            ]
        });
        return new WorkflowExecutionEngine(_db, catalog, policy, invoker, new NoopBus(),
            NullLogger<WorkflowExecutionEngine>.Instance);
    }

    [Fact]
    public async Task HappyPath_CheckpointsEachStep_ThenCompletes()
    {
        var engine = Engine(new ScriptedPolicy(), new ScriptedInvoker(), new InMemoryWorkflowDefinitionCatalog());
        var handle = await engine.StartAsync("wf.demo", new { }, CorrelationId.New());

        var terminals = new List<WorkflowStepProgress>();
        await foreach (var p in engine.ResumeAsync(handle.RunId))
            terminals.Add(p);

        Assert.Contains(terminals, p => p.Status == WorkflowRunStatus.Checkpointed);
        Assert.Equal(WorkflowRunStatus.Completed, terminals[^1].Status);
        Assert.True(terminals[^1].IsTerminal);

        var state = await engine.GetStateAsync(handle.RunId);
        Assert.Equal(WorkflowRunStatus.Completed, state!.Status);
        Assert.Equal(2, state.CurrentStepIndex);
    }

    [Fact]
    public async Task IndeterminateStep_SuspendsRequiresReconciliation_AndResumeDoesNotRetry()
    {
        var invoker = new ScriptedInvoker { Result = CapabilityResult.Indeterminate("did shutdown happen?") };
        var engine = Engine(new ScriptedPolicy(), invoker, new InMemoryWorkflowDefinitionCatalog());
        var handle = await engine.StartAsync("wf.demo", new { }, CorrelationId.New());

        WorkflowStepProgress? last = null;
        await foreach (var p in engine.ResumeAsync(handle.RunId))
            last = p;

        Assert.Equal(WorkflowRunStatus.SuspendedRequiresReconciliation, last!.Status);
        Assert.True(last.IsTerminal);
        Assert.Equal(1, invoker.Count);

        last = null;
        await foreach (var p in engine.ResumeAsync(handle.RunId))
            last = p;

        Assert.Equal(WorkflowRunStatus.SuspendedRequiresReconciliation, last!.Status);
        Assert.Equal(1, invoker.Count); // never auto-retried (CRIT-02)
    }

    [Fact]
    public async Task ConfirmationRequired_SuspendsWithoutInvoking()
    {
        var policy = new ScriptedPolicy { Outcome = AuthorizationOutcome.RequiresConfirmation };
        var invoker = new ScriptedInvoker();
        var engine = Engine(policy, invoker, new InMemoryWorkflowDefinitionCatalog());
        var handle = await engine.StartAsync("wf.demo", new { }, CorrelationId.New());

        WorkflowStepProgress? last = null;
        await foreach (var p in engine.ResumeAsync(handle.RunId))
            last = p;

        Assert.Equal(WorkflowRunStatus.Suspended, last!.Status);
        Assert.Equal(0, invoker.Count);
    }

    [Theory]
    [InlineData(false, WorkflowRunStatus.Cancelled)]
    [InlineData(true, WorkflowRunStatus.SuspendedRequiresReconciliation)]
    public async Task CancellingAnInFlightStepStopsTheNextStepAndKeepsAnUncertainOutcome(
        bool uncertain, WorkflowRunStatus expected)
    {
        var pending = new TaskCompletionSource<CapabilityResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var invoker = new ScriptedInvoker { Pending = pending.Task };
        var engine = Engine(new ScriptedPolicy(), invoker, new InMemoryWorkflowDefinitionCatalog());
        var handle = await engine.StartAsync("wf.demo", new { }, CorrelationId.New());
        await using var execution = engine.ResumeAsync(handle.RunId).GetAsyncEnumerator();

        Assert.True(await execution.MoveNextAsync());
        Assert.Equal(WorkflowRunStatus.StepExecuting, execution.Current.Status);
        var advance = execution.MoveNextAsync().AsTask();
        await invoker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            await engine.CancelAsync(handle.RunId);
        }
        finally
        {
            pending.SetResult(uncertain ? CapabilityResult.Indeterminate("Check whether the step took effect")
                : CapabilityResult.Success());
        }

        Assert.True(await advance);
        Assert.True(execution.Current.IsTerminal);
        Assert.Equal(expected, execution.Current.Status);
        Assert.Equal(expected, (await engine.GetStateAsync(handle.RunId))!.Status);
        Assert.Equal(1, invoker.Count);
    }

    private sealed class ScriptedPolicy : IAuthorizeExecution
    {
        public AuthorizationOutcome Outcome { get; set; } = AuthorizationOutcome.Authorized;

        public AuthorizationDecision Authorize(AuthorizationRequest request) =>
            Outcome switch
            {
                AuthorizationOutcome.Authorized => AuthorizationDecision.Authorized(new AuthorizationToken
                {
                    TokenId = Guid.NewGuid(),
                    CapabilityId = request.CapabilityId.Value,
                    ArgumentHash = "h",
                    RequestingModuleIdentity = request.RequestingModuleIdentity,
                    IssuedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
                    CorrelationId = request.CorrelationId,
                    Signature = "s"
                }),
                AuthorizationOutcome.RequiresConfirmation => AuthorizationDecision.NeedsConfirmation(new ConfirmationPromptSpec
                {
                    PromptId = "p",
                    CapabilityId = request.CapabilityId.Value,
                    CapabilityDisplayName = "x",
                    RiskTier = RiskTierDisplay.High,
                    ScopeDescription = "s",
                    RequestingModuleIdentity = request.RequestingModuleIdentity,
                    AvailableScopes = [PermissionGrantScope.AllowOnce, PermissionGrantScope.Deny]
                }),
                _ => AuthorizationDecision.Denied(DenialCode.InsufficientPermission, "no")
            };

        public AuthorizationToken IssuePreApprovedToken(
            CapabilityId capabilityId,
            object arguments,
            string requestingModuleIdentity,
            CorrelationId correlationId) =>
            new AuthorizationToken
            {
                TokenId = Guid.NewGuid(),
                CapabilityId = capabilityId.Value,
                ArgumentHash = "h",
                RequestingModuleIdentity = requestingModuleIdentity,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
                CorrelationId = correlationId,
                Signature = "s"
            };
    }

    private sealed class ScriptedInvoker : IInvokeCapability
    {
        public CapabilityResult Result { get; set; } = CapabilityResult.Success("ok");
        public Task<CapabilityResult>? Pending { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count { get; private set; }

        public Task<CapabilityResult> InvokeAsync(
            CapabilityId capabilityId, object arguments, AuthorizationToken authorizationToken,
            CorrelationId correlationId, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        {
            Count++;
            Entered.TrySetResult();
            return Pending ?? Task.FromResult(Result);
        }
    }

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase =>
            new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
