using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class ListWorkflowsHandlerTests
{
    [Fact]
    public async Task ListsEnabledWorkflowsOnly_WithTheirSteps()
    {
        var handler = new ListWorkflowsHandler(
            new Store(Recipe("Focus Mode", true), Recipe("Hidden", false)), NullLogger<ListWorkflowsHandler>.Instance);

        var result = await handler.ExecuteAsync(new ListWorkflowsArgs(), default);

        var text = System.Text.Json.JsonSerializer.Serialize(result.OutputPayload);
        Assert.Contains("Focus Mode: Lower volume", text);
        Assert.DoesNotContain("Hidden", text);
    }

    private static WorkflowRecipe Recipe(string name, bool enabled) => new()
    {
        Id = name, Name = name, TriggerPhrase = name, IsEnabled = enabled,
        Steps = [new WorkflowStep { Order = 1, CapabilityId = "SetSystemVolume",
            Parameters = new Dictionary<string, object>(), Description = "Lower volume" }]
    };

    private sealed class Store(params WorkflowRecipe[] recipes) : IWorkflowRecipeStore
    {
        public Task<IReadOnlyList<WorkflowRecipe>> GetAllAsync() => Task.FromResult<IReadOnlyList<WorkflowRecipe>>(recipes);
        public Task<WorkflowRecipe?> GetByTriggerAsync(string phrase) => throw new NotSupportedException();
        public Task SaveAsync(WorkflowRecipe recipe) => throw new NotSupportedException();
        public Task DeleteAsync(string id) => throw new NotSupportedException();
    }
}
