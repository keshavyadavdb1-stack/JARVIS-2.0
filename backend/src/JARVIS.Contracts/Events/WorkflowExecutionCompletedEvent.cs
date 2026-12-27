using JARVIS.Contracts.Common;

namespace JARVIS.Contracts.Events;

/// <summary>Published by IWorkflowExecutor after a recipe finishes executing.</summary>
public sealed record WorkflowExecutionCompletedEvent : JarvisEventBase
{
    /// <summary>Identifier of the recipe that was executed.</summary>
    public required string RecipeId { get; init; }
    /// <summary>Human-readable name of the recipe.</summary>
    public required string RecipeName { get; init; }
    /// <summary>Whether all steps completed successfully.</summary>
    public required bool Succeeded { get; init; }
    /// <summary>Number of steps that completed without error.</summary>
    public required int CompletedSteps { get; init; }
    /// <summary>Total number of steps in the recipe.</summary>
    public required int TotalSteps { get; init; }
}
