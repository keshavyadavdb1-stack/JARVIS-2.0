using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.EventBus;
using JARVIS.WorkflowRuntime.UserWorkflows;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.WorkflowAutomation.Tests;

// ── Helpers ───────────────────────────────────────────────────────────────────

file sealed class TempDb : IDisposable
{
    private readonly string _path;
    public JarvisDatabase Db { get; }

    public TempDb()
    {
        _path = Path.Combine(Path.GetTempPath(), $"wf_test_{Guid.NewGuid():N}.db");
        Db = new JarvisDatabase(_path, NullLogger<JarvisDatabase>.Instance);
        Db.InitializeAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        Db.Dispose();
        try { File.Delete(_path); } catch { }
        try { File.Delete(_path + "-wal"); } catch { }
        try { File.Delete(_path + "-shm"); } catch { }
    }
}

file static class Recipes
{
    public static WorkflowRecipe Simple(string id = "r1", string trigger = "test workflow") =>
        new WorkflowRecipe
        {
            Id            = id,
            Name          = "Test",
            TriggerPhrase = trigger,
            IsEnabled     = true,
            CreatedAt     = DateTimeOffset.UtcNow,
            Steps         =
            [
                new WorkflowStep
                {
                    Order        = 1,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object> { ["level"] = "50" },
                },
                new WorkflowStep
                {
                    Order        = 2,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object> { ["level"] = "60" },
                },
            ],
        };
}

// Tracks which steps were invoked
file sealed class ScriptedInvoker : IInvokeCapability
{
    private readonly Queue<bool> _successes;
    public List<string> Invocations { get; } = [];

    public ScriptedInvoker(params bool[] successes)
    {
        _successes = new Queue<bool>(successes.Length > 0 ? successes : [true, true]);
    }

    public Task<CapabilityResult> InvokeAsync(
        CapabilityId capabilityId, object arguments, AuthorizationToken authorizationToken,
        CorrelationId correlationId, string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        Invocations.Add(capabilityId.Value);
        bool success = _successes.Count > 0 ? _successes.Dequeue() : true;
        var result = success
            ? CapabilityResult.Success("ok")
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, "scripted failure");
        return Task.FromResult(result);
    }
}

file sealed class AlwaysAuthorize : IAuthorizeExecution
{
    public AuthorizationDecision Authorize(AuthorizationRequest request) =>
        AuthorizationDecision.Authorized(new AuthorizationToken
        {
            TokenId                = Guid.NewGuid(),
            CapabilityId           = request.CapabilityId.Value,
            ArgumentHash           = "",
            RequestingModuleIdentity = request.RequestingModuleIdentity,
            IssuedAt               = DateTimeOffset.UtcNow,
            ExpiresAt              = DateTimeOffset.UtcNow.AddMinutes(1),
            CorrelationId          = request.CorrelationId,
            Signature              = "test-signature",
        });

    public AuthorizationToken IssuePreApprovedToken(
        CapabilityId capabilityId,
        object arguments,
        string requestingModuleIdentity,
        CorrelationId correlationId) =>
        new AuthorizationToken
        {
            TokenId                = Guid.NewGuid(),
            CapabilityId           = capabilityId.Value,
            ArgumentHash           = "",
            RequestingModuleIdentity = requestingModuleIdentity,
            IssuedAt               = DateTimeOffset.UtcNow,
            ExpiresAt              = DateTimeOffset.UtcNow.AddMinutes(1),
            CorrelationId          = correlationId,
            Signature              = "test-signature",
        };
}

// ── Tests ─────────────────────────────────────────────────────────────────────

public sealed class WorkflowRecipeStoreTests
{
    [Fact]
    public async Task WorkflowRecipeStore_SaveAndLoad_RoundTrip()
    {
        using var db    = new TempDb();
        var store       = new WorkflowRecipeStore(db.Db, NullLogger<WorkflowRecipeStore>.Instance);
        var recipe      = Recipes.Simple();

        await store.SaveAsync(recipe);
        var all = await store.GetAllAsync();

        Assert.Single(all);
        Assert.Equal(recipe.Id,            all[0].Id);
        Assert.Equal(recipe.Name,          all[0].Name);
        Assert.Equal(recipe.TriggerPhrase, all[0].TriggerPhrase);
        Assert.Equal(2,                    all[0].Steps.Count);
        Assert.Equal("SetSystemVolume",    all[0].Steps[0].CapabilityId);
    }

    [Fact]
    public async Task WorkflowRecipeStore_GetByTrigger_CaseInsensitive()
    {
        using var db = new TempDb();
        var store    = new WorkflowRecipeStore(db.Db, NullLogger<WorkflowRecipeStore>.Instance);
        await store.SaveAsync(Recipes.Simple(trigger: "morning routine"));

        var found = await store.GetByTriggerAsync("MORNING ROUTINE");
        Assert.NotNull(found);
        Assert.Equal("morning routine", found!.TriggerPhrase);
    }
}

public sealed class WorkflowExecutorTests
{
    private static WorkflowExecutor MakeExecutor(IInvokeCapability invoker) =>
        new WorkflowExecutor(
            invoker,
            new AlwaysAuthorize(),
            new InProcessEventBus(NullLogger<InProcessEventBus>.Instance),
            NullLogger<WorkflowExecutor>.Instance);

    [Fact]
    public async Task WorkflowExecutor_ExecutesStepsInOrder()
    {
        var invoker  = new ScriptedInvoker(true, true);
        var executor = MakeExecutor(invoker);
        var recipe   = Recipes.Simple();

        var result = await executor.ExecuteAsync(recipe);

        Assert.True(result.Succeeded);
        Assert.Equal(2, result.CompletedSteps);
        Assert.Equal(2, invoker.Invocations.Count);
        // Both steps call SetSystemVolume
        // The recipe names the capability; dispatch must use its registered id.
        Assert.All(invoker.Invocations, id => Assert.Equal(CapabilityId.SetSystemVolume.Value, id));
    }

    [Fact]
    public async Task WorkflowExecutor_StopsOnFailure_WhenContinueOnFailureIsFalse()
    {
        var invoker  = new ScriptedInvoker(false, true); // step 1 fails
        var executor = MakeExecutor(invoker);
        var recipe   = Recipes.Simple(); // ContinueOnFailure = false by default

        var result = await executor.ExecuteAsync(recipe);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.FailedStep);
        Assert.Single(invoker.Invocations); // step 2 never ran
    }

    [Fact]
    public async Task WorkflowExecutor_ContinuesOnFailure_WhenFlagIsTrue()
    {
        var invoker  = new ScriptedInvoker(false, true); // step 1 fails
        var executor = MakeExecutor(invoker);
        var recipe   = new WorkflowRecipe
        {
            Id            = "r1",
            Name          = "Test",
            TriggerPhrase = "test",
            IsEnabled     = true,
            CreatedAt     = DateTimeOffset.UtcNow,
            Steps         =
            [
                new WorkflowStep
                {
                    Order             = 1,
                    CapabilityId      = "SetSystemVolume",
                    Parameters        = new Dictionary<string, object>(),
                    ContinueOnFailure = true,   // keep going even if this fails
                },
                new WorkflowStep
                {
                    Order        = 2,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object>(),
                },
            ],
        };

        var result = await executor.ExecuteAsync(recipe);

        Assert.True(result.Succeeded);  // both steps counted as completed
        Assert.Equal(2, result.CompletedSteps);
        Assert.Equal(2, invoker.Invocations.Count);
    }

    [Fact]
    public async Task WorkflowExecutor_PublishesCompletedEvent()
    {
        var bus      = new InProcessEventBus(NullLogger<InProcessEventBus>.Instance);
        WorkflowExecutionCompletedEvent? fired = null;
        bus.Subscribe<WorkflowExecutionCompletedEvent>(e => { fired = e; return Task.CompletedTask; });

        var executor = new WorkflowExecutor(
            new ScriptedInvoker(true, true),
            new AlwaysAuthorize(),
            bus,
            NullLogger<WorkflowExecutor>.Instance);

        await executor.ExecuteAsync(Recipes.Simple());
        await Task.Delay(100); // let async subscriber run

        Assert.NotNull(fired);
        Assert.True(fired!.Succeeded);
        Assert.Equal("r1", fired.RecipeId);
    }
}

public sealed class WorkflowTriggerRecognizerTests
{
    [Fact]
    public async Task WorkflowTriggerRecognizer_MatchesCaseInsensitive()
    {
        using var db = new TempDb();
        var store    = new WorkflowRecipeStore(db.Db, NullLogger<WorkflowRecipeStore>.Instance);
        await store.SaveAsync(Recipes.Simple(trigger: "morning routine"));

        var recognizer = new WorkflowTriggerRecognizer(
            store, NullLogger<WorkflowTriggerRecognizer>.Instance);

        var match = await recognizer.TryMatchAsync("Run my Morning Routine please");
        Assert.NotNull(match);
        Assert.Equal("morning routine", match!.TriggerPhrase);
    }

    [Fact]
    public async Task WorkflowTriggerRecognizer_NoMatch_ReturnsNull()
    {
        using var db = new TempDb();
        var store    = new WorkflowRecipeStore(db.Db, NullLogger<WorkflowRecipeStore>.Instance);
        await store.SaveAsync(Recipes.Simple(trigger: "morning routine"));

        var recognizer = new WorkflowTriggerRecognizer(
            store, NullLogger<WorkflowTriggerRecognizer>.Instance);

        var match = await recognizer.TryMatchAsync("what is the weather today");
        Assert.Null(match);
    }
}

public sealed class BuiltInRecipesTests
{
    [Fact]
    public void BuiltInRecipes_AreValid_AllStepsHaveCapabilityId()
    {
        foreach (var recipe in BuiltInRecipes.All)
        {
            Assert.NotEmpty(recipe.Id);
            Assert.NotEmpty(recipe.Name);
            Assert.NotEmpty(recipe.TriggerPhrase);
            Assert.NotEmpty(recipe.Steps);
            Assert.All(recipe.Steps, s => Assert.NotEmpty(s.CapabilityId));
            Assert.All(recipe.Steps, s => Assert.True(s.Order > 0));
        }
    }

    [Fact]
    public async Task BuiltInRecipes_SeedAsync_IsIdempotent()
    {
        using var db = new TempDb();
        var store    = new WorkflowRecipeStore(db.Db, NullLogger<WorkflowRecipeStore>.Instance);

        await BuiltInRecipes.SeedAsync(store);
        await BuiltInRecipes.SeedAsync(store); // second call must not duplicate

        var all = await store.GetAllAsync();
        Assert.Equal(BuiltInRecipes.All.Count, all.Count);
    }
}
