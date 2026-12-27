using JARVIS.Contracts.Interfaces;

namespace JARVIS.WorkflowRuntime.UserWorkflows;

/// <summary>
/// Seeds the built-in workflow recipes and refreshes their stored copies.
/// Called from JARVIS.Host after the database is initialized.
/// </summary>
public static class BuiltInRecipes
{
    /// <summary>
    /// Adds missing built-ins and refreshes stored ones, keeping whether each is enabled.
    /// Idempotent — safe to call on every startup.
    /// </summary>
    public static async Task SeedAsync(IWorkflowRecipeStore store)
    {
        // Built-ins are refreshed every start so stored copies pick up corrections; the
        // user's choice to disable one is kept. User recipes are never touched.
        var existing = (await store.GetAllAsync()).ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var recipe in All)
            await store.SaveAsync(existing.TryGetValue(recipe.Id, out var stored)
                ? recipe with { IsEnabled = stored.IsEnabled, CreatedAt = stored.CreatedAt }
                : recipe);
    }

    /// <summary>All three built-in recipe definitions.</summary>
    public static IReadOnlyList<WorkflowRecipe> All { get; } = BuildAll();

    private static List<WorkflowRecipe> BuildAll() =>
    [
        // 1. Morning Routine
        new WorkflowRecipe
        {
            Id            = "builtin-morning-routine",
            Name          = "Morning Routine",
            TriggerPhrase = "morning routine",
            IsEnabled     = true,
            CreatedAt     = DateTimeOffset.UtcNow,
            Steps         =
            [
                new WorkflowStep
                {
                    Order        = 1,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object> { ["level"] = 50 },
                    Description  = "Set volume to 50%",
                },
                new WorkflowStep
                {
                    Order        = 2,
                    CapabilityId = "LaunchApplication",
                    Parameters   = new Dictionary<string, object> { ["appIdentifier"] = "chrome" },
                    Description  = "Open Chrome",
                    ContinueOnFailure = true,
                },
            ],
        },

        // 2. Focus Mode
        new WorkflowRecipe
        {
            Id            = "builtin-focus-mode",
            Name          = "Focus Mode",
            TriggerPhrase = "focus mode",
            IsEnabled     = true,
            CreatedAt     = DateTimeOffset.UtcNow,
            Steps         =
            [
                new WorkflowStep
                {
                    Order        = 1,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object> { ["level"] = 10 },
                    Description  = "Lower volume to 10%",
                },
                new WorkflowStep
                {
                    Order        = 2,
                    CapabilityId = "ShowDesktop",
                    Parameters   = new Dictionary<string, object>(),
                    Description  = "Clear the desktop",
                    ContinueOnFailure = true,
                },
            ],
        },

        // 3. End of Day
        new WorkflowRecipe
        {
            Id            = "builtin-end-of-day",
            Name          = "End of Day",
            TriggerPhrase = "end of day",
            IsEnabled     = true,
            CreatedAt     = DateTimeOffset.UtcNow,
            Steps         =
            [
                new WorkflowStep
                {
                    Order        = 1,
                    CapabilityId = "TakeScreenshot",
                    Parameters   = new Dictionary<string, object>(),
                    Description  = "Take end-of-day screenshot",
                    ContinueOnFailure = true,
                },
                new WorkflowStep
                {
                    Order        = 2,
                    CapabilityId = "SetSystemVolume",
                    Parameters   = new Dictionary<string, object> { ["level"] = 30 },
                    Description  = "Lower volume to 30%",
                },
            ],
        },
    ];
}
