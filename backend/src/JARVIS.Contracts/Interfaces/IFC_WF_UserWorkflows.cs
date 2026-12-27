namespace JARVIS.Contracts.Interfaces;

// ── Models ─────────────────────────────────────────────────────────────────

/// <summary>
/// A named, user-defined multi-step workflow that chains JARVIS capabilities.
/// Triggered by a phrase match (e.g. "morning routine").
/// </summary>
public sealed record WorkflowRecipe
{
    /// <summary>Unique identifier (GUID string).</summary>
    public required string Id { get; init; }

    /// <summary>Display name shown to the user (e.g. "Morning Routine").</summary>
    public required string Name { get; init; }

    /// <summary>Phrase that triggers this workflow (e.g. "morning routine").</summary>
    public required string TriggerPhrase { get; init; }

    /// <summary>Ordered list of capability steps to execute.</summary>
    public required IReadOnlyList<WorkflowStep> Steps { get; init; }

    /// <summary>Whether this recipe is active.</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>UTC timestamp when the recipe was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A single capability invocation within a <see cref="WorkflowRecipe"/>.</summary>
public sealed record WorkflowStep
{
    /// <summary>Execution order (1-based).</summary>
    public required int Order { get; init; }

    /// <summary>Capability identifier (e.g. "SetSystemVolume").</summary>
    public required string CapabilityId { get; init; }

    /// <summary>Key/value parameters forwarded to the capability handler.</summary>
    public required IReadOnlyDictionary<string, object> Parameters { get; init; }

    /// <summary>Optional human-readable description of this step.</summary>
    public string? Description { get; init; }

    /// <summary>When true, execution continues even if this step fails.</summary>
    public bool ContinueOnFailure { get; init; } = false;

    /// <summary>Milliseconds to wait after this step completes before the next.</summary>
    public int DelayAfterMs { get; init; } = 0;
}

/// <summary>Result of executing a <see cref="WorkflowRecipe"/>.</summary>
public sealed record WorkflowExecutionResult
{
    /// <summary>Whether all required steps completed successfully.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Number of steps that completed (including those that failed with ContinueOnFailure).</summary>
    public required int CompletedSteps { get; init; }

    /// <summary>Total steps in the recipe.</summary>
    public required int TotalSteps { get; init; }

    /// <summary>Order of the step that caused a stop, if any.</summary>
    public int? FailedStep { get; init; }

    /// <summary>Error message from the step that stopped execution, if any.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Total wall-clock time for the execution.</summary>
    public required TimeSpan Duration { get; init; }
}

// ── Interfaces ─────────────────────────────────────────────────────────────

/// <summary>Persists and retrieves user-defined workflow recipes.</summary>
public interface IWorkflowRecipeStore
{
    /// <summary>Returns all stored recipes.</summary>
    Task<IReadOnlyList<WorkflowRecipe>> GetAllAsync();

    /// <summary>Returns the first enabled recipe whose TriggerPhrase matches <paramref name="phrase"/> (case-insensitive), or null.</summary>
    Task<WorkflowRecipe?> GetByTriggerAsync(string phrase);

    /// <summary>Inserts or updates a recipe.</summary>
    Task SaveAsync(WorkflowRecipe recipe);

    /// <summary>Deletes a recipe by id.</summary>
    Task DeleteAsync(string id);
}

/// <summary>Executes a <see cref="WorkflowRecipe"/> step-by-step.</summary>
public interface IWorkflowExecutor
{
    /// <summary>Executes all steps in the recipe and returns the result.</summary>
    Task<WorkflowExecutionResult> ExecuteAsync(WorkflowRecipe recipe, CancellationToken ct = default);
}

/// <summary>Checks whether a user input phrase matches a known workflow trigger.</summary>
public interface IWorkflowTriggerRecognizer
{
    /// <summary>Returns the matching recipe, or null if no recipe matches.</summary>
    Task<WorkflowRecipe?> TryMatchAsync(string userInput);
}
