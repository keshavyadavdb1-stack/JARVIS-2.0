using JARVIS.Contracts.Capabilities;

namespace JARVIS.WorkflowRuntime;

/// <summary>In-process catalog entry. Definitions are first-party only in V1.</summary>
public sealed record WorkflowDefinition
{
    public required string DefinitionId { get; init; }
    public required string DisplayName { get; init; }
    public required IReadOnlyList<WorkflowStepDefinition> Steps { get; init; }
}

public sealed record WorkflowStepDefinition
{
    public required CapabilityId CapabilityId { get; init; }
    public required object Arguments { get; init; }
    public string? Description { get; init; }
}

public interface IWorkflowDefinitionCatalog
{
    bool TryGet(string definitionId, out WorkflowDefinition? definition);
    void Register(WorkflowDefinition definition);
    IReadOnlyList<WorkflowDefinition> GetAll();
}

public sealed class InMemoryWorkflowDefinitionCatalog : IWorkflowDefinitionCatalog
{
    private readonly Dictionary<string, WorkflowDefinition> _defs = new(StringComparer.Ordinal);

    public bool TryGet(string definitionId, out WorkflowDefinition? definition) =>
        _defs.TryGetValue(definitionId, out definition);

    public void Register(WorkflowDefinition definition) => _defs[definition.DefinitionId] = definition;

    public IReadOnlyList<WorkflowDefinition> GetAll() => _defs.Values.ToList();
}
