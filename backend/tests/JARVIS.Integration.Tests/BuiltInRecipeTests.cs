using Xunit;
using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.WorkflowRuntime.UserWorkflows;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Integration.Tests;

/// <summary>
/// The built-in recipes must reach real capabilities with arguments their handlers accept,
/// and "run workflow &lt;name&gt;" must run them.
/// </summary>
public sealed class BuiltInRecipeTests
{
    private static readonly JsonSerializerOptions HandlerBinding = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task EveryBuiltInRecipe_RunsToTheEnd_WithArgumentsItsHandlersAccept()
    {
        foreach (var recipe in BuiltInRecipes.All)
        {
            var invoker = new BindingInvoker();
            var executor = new WorkflowExecutor(invoker, new Allow(), new SilentBus(),
                NullLogger<WorkflowExecutor>.Instance);

            var run = await executor.ExecuteAsync(recipe);

            Assert.True(run.Succeeded, $"{recipe.Name}: {run.ErrorMessage}");
            Assert.Equal(recipe.Steps.Count, invoker.Invoked.Count);
        }
    }

    [Fact]
    public async Task StoredCopiesOfBuiltIns_AreRefreshed_KeepingWhetherTheyAreEnabled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jarvis-recipes-{Guid.NewGuid():N}.db");
        using (var db = new JarvisDatabase(path, NullLogger<JarvisDatabase>.Instance))
        {
            await db.InitializeAsync();
            var store = new WorkflowRecipeStore(db, NullLogger<WorkflowRecipeStore>.Instance);
            var shipped = BuiltInRecipes.All[0];
            await store.SaveAsync(shipped with
            {
                IsEnabled = false,
                Steps = [new WorkflowStep { Order = 1, CapabilityId = "Speak", Parameters = new Dictionary<string, object>() }]
            });

            await BuiltInRecipes.SeedAsync(store);

            var stored = (await store.GetAllAsync()).Single(r => r.Id == shipped.Id);
            Assert.False(stored.IsEnabled);
            Assert.Equal(shipped.Steps.Select(s => s.CapabilityId), stored.Steps.Select(s => s.CapabilityId));
            Assert.Equal(BuiltInRecipes.All.Count, (await store.GetAllAsync()).Count);
        }
        try { File.Delete(path); } catch { /* temp file */ }
    }

    [Fact]
    public async Task UnknownStepName_FailsTheRun_WithoutDispatching()
    {
        var invoker = new BindingInvoker();
        var executor = new WorkflowExecutor(invoker, new Allow(), new SilentBus(), NullLogger<WorkflowExecutor>.Instance);

        var run = await executor.ExecuteAsync(new WorkflowRecipe
        {
            Id = "x", Name = "x", TriggerPhrase = "x",
            Steps = [new WorkflowStep { Order = 1, CapabilityId = "Speak", Parameters = new Dictionary<string, object>() }]
        });

        Assert.False(run.Succeeded);
        Assert.Empty(invoker.Invoked);
    }

    private sealed class BindingInvoker : IInvokeCapability
    {
        public List<CapabilityId> Invoked { get; } = [];

        public Task<CapabilityResult> InvokeAsync(CapabilityId capabilityId, object arguments,
            AuthorizationToken authorizationToken, CorrelationId correlationId, string? idempotencyKey = null,
            CancellationToken cancellationToken = default)
        {
            Invoked.Add(capabilityId);
            var json = JsonSerializer.Serialize(arguments);
            // Bind exactly as CapabilityHandlerBase does; a mismatched argument throws here.
            if (capabilityId == CapabilityId.SetSystemVolume)
                Assert.NotNull(JsonSerializer.Deserialize<SetSystemVolumeArgs>(json, HandlerBinding)!.Level);
            else if (capabilityId == CapabilityId.LaunchApplication)
                Assert.False(string.IsNullOrEmpty(
                    JsonSerializer.Deserialize<LaunchApplicationArgs>(json, HandlerBinding)!.AppIdentifier));
            else if (capabilityId != CapabilityId.ShowDesktop && capabilityId != CapabilityId.TakeScreenshot)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"Unexpected capability {capabilityId.Value}"));
            return Task.FromResult(CapabilityResult.Success(new { ok = true }));
        }
    }

    private sealed class Allow : IAuthorizeExecution
    {
        public AuthorizationDecision Authorize(AuthorizationRequest request) =>
            AuthorizationDecision.Authorized(new AuthorizationToken
            {
                TokenId = Guid.NewGuid(),
                CapabilityId = request.CapabilityId.Value,
                ArgumentHash = "",
                RequestingModuleIdentity = request.RequestingModuleIdentity,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
                CorrelationId = request.CorrelationId,
                Signature = "test"
            });

        public AuthorizationToken IssuePreApprovedToken(CapabilityId capabilityId, object arguments,
            string requestingModuleIdentity, CorrelationId correlationId) =>
            Authorize(new AuthorizationRequest
            {
                CapabilityId = capabilityId, Arguments = arguments,
                RequestingModuleIdentity = requestingModuleIdentity, CorrelationId = correlationId,
                IsAttendedSession = false
            }).Token!;
    }

    private sealed class SilentBus : IEventBus
    {
        public void Publish<T>(T evt) where T : JarvisEventBase { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : JarvisEventBase => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }
}
