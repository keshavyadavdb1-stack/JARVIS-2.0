using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.WorkflowRuntime.UserWorkflows;

/// <summary>
/// Checks whether a user input phrase matches the trigger phrase of any
/// enabled <see cref="WorkflowRecipe"/>, using case-insensitive substring matching.
/// </summary>
public sealed class WorkflowTriggerRecognizer : IWorkflowTriggerRecognizer
{
    private readonly IWorkflowRecipeStore _store;
    private readonly ILogger<WorkflowTriggerRecognizer> _logger;

    public WorkflowTriggerRecognizer(
        IWorkflowRecipeStore store,
        ILogger<WorkflowTriggerRecognizer> logger)
    {
        _store  = store;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<WorkflowRecipe?> TryMatchAsync(string userInput)
    {
        if (string.IsNullOrWhiteSpace(userInput))
            return null;

        var recipes = await _store.GetAllAsync();
        var input   = userInput.Trim().ToLowerInvariant();

        foreach (var recipe in recipes)
        {
            if (!recipe.IsEnabled) continue;

            var trigger = recipe.TriggerPhrase.Trim().ToLowerInvariant();
            if (input.Contains(trigger, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug(
                    "[WorkflowTriggerRecognizer] Matched recipe '{Name}' for input '{Input}'",
                    recipe.Name, userInput);
                return recipe;
            }
        }

        return null;
    }
}
