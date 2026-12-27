using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// IFC-TP-02 — IExecutionPlanValidator implementation.
/// Validates execution plans against capability schemas, policy, and constraints.
/// </summary>
internal sealed class ExecutionPlanValidator : IExecutionPlanValidator
{
    private readonly ICapabilityRegistry _capabilityRegistry;
    private readonly IActionPlanValidation _actionPlanValidator;
    private readonly ILogger<ExecutionPlanValidator> _logger;
    private readonly ICapabilityArgumentSchemaProvider? _schemas;

    public ExecutionPlanValidator(
        ICapabilityRegistry capabilityRegistry,
        IActionPlanValidation actionPlanValidator,
        ILogger<ExecutionPlanValidator> logger,
        ICapabilityArgumentSchemaProvider? schemas = null)
    {
        _capabilityRegistry = capabilityRegistry;
        _actionPlanValidator = actionPlanValidator;
        _logger = logger;
        _schemas = schemas;
    }

    public ExecutionPlanValidationResult Validate(ExecutionPlan plan)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        _logger.LogInformation("[ExecutionPlanValidator] Validating plan {PlanId} with {StepCount} steps", 
            plan.PlanId, plan.Steps?.Count ?? 0);

        // 1. Basic structural validation
        ValidateStructure(plan, errors, warnings);

        if (plan.Steps is { Count: > 0 })
        {
            ValidateSteps(plan, errors, warnings);
            ValidateDependencies(plan, errors, warnings);
            ValidateBudgets(plan, errors, warnings);
            ValidateRiskTiers(plan, errors, warnings);
            ValidateCapabilities(plan, errors, warnings);
        }

        var outcome = errors.Count > 0 
            ? ExecutionPlanValidationOutcome.Invalid 
            : (plan.RequiresConfirmation ? ExecutionPlanValidationOutcome.RequiresConfirmation : ExecutionPlanValidationOutcome.Valid);

        return new ExecutionPlanValidationResult
        {
            Outcome = outcome,
            Errors = errors,
            Warnings = warnings,
            RequiresUserConfirmation = outcome == ExecutionPlanValidationOutcome.RequiresConfirmation,
            OffendingStep = errors.Count > 0 ? plan.Steps?.FirstOrDefault() : null
        };
    }

    private void ValidateStructure(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(plan.PlanId))
            errors.Add("PlanId is required");

        if (string.IsNullOrWhiteSpace(plan.OriginalRequest))
            errors.Add("OriginalRequest is required");

        if (string.IsNullOrWhiteSpace(plan.Goal))
            errors.Add("Goal is required");

        if (plan.Version < 1)
            errors.Add("Version must be >= 1");

        if (plan.Steps == null || plan.Steps.Count == 0)
            errors.Add("At least one step is required");

        if (plan.TimeBudget <= TimeSpan.Zero)
            errors.Add("TimeBudget must be positive");
    }

    private void ValidateSteps(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        var seenIndices = new HashSet<int>();

        foreach (var step in plan.Steps)
        {
            // Check step index uniqueness and ordering
            if (!seenIndices.Add(step.StepIndex))
                errors.Add($"Duplicate step index: {step.StepIndex}");

            if (step.StepIndex < 0)
                errors.Add($"Step index must be >= 0: {step.StepIndex}");

            // Validate capability exists
            if (string.IsNullOrWhiteSpace(step.CapabilityId.Value))
                errors.Add($"Step {step.StepIndex}: CapabilityId is required");

            // Validate arguments (non-null object)
            if (step.Arguments == null)
                warnings.Add($"Step {step.StepIndex}: Arguments is null (will use defaults)");

            // Validate timeout
            if (step.Timeout <= TimeSpan.Zero)
                errors.Add($"Step {step.StepIndex}: Timeout must be positive");

            if (step.Timeout > TimeSpan.FromMinutes(5))
                warnings.Add($"Step {step.StepIndex}: Timeout exceeds 5 minutes");

            // Validate risk tier
            if (step.DeclaredRiskTier < RiskTier.Low || step.DeclaredRiskTier > RiskTier.Critical)
                errors.Add($"Step {step.StepIndex}: Invalid risk tier");
        }

        // Check sequential ordering
        var expectedIndex = 0;
        foreach (var step in plan.Steps.OrderBy(s => s.StepIndex))
        {
            if (step.StepIndex != expectedIndex)
                warnings.Add($"Step indices not sequential: expected {expectedIndex}, got {step.StepIndex}");
            expectedIndex++;
        }
    }

    private void ValidateDependencies(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        var previous = new HashSet<string>(StringComparer.Ordinal);
        var previousOutputs = new HashSet<string>(StringComparer.Ordinal);
        var stepIds = plan.Steps.Select(TaskOutputBindings.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var step in plan.Steps)
        {
            var id = TaskOutputBindings.Id(step);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<StepInputBinding> bindings = step.ForEach is { } iteration
                ? step.InputBindings.Append(iteration) : step.InputBindings;
            foreach (var binding in bindings)
            {
                if (binding is null || string.IsNullOrWhiteSpace(binding.Argument) ||
                    !targets.Add(binding.Argument) || !ValidOutputPath(binding.OutputPath))
                {
                    errors.Add($"Step '{id}' has an invalid or duplicate argument binding.");
                    continue;
                }
                if (binding.SourceStepId is null || !previous.Contains(binding.SourceStepId))
                    errors.Add($"Step '{id}' must bind to an earlier step, but references '{binding.SourceStepId}'.");
                if (ReferenceEquals(binding, step.ForEach))
                {
                    if (binding.UseCurrentItem || binding.Transform is not null)
                        errors.Add($"Step '{id}' must select an untransformed array for iteration.");
                    continue;
                }
                if (binding.UseCurrentItem && (step.ForEach is not { } each ||
                    binding.SourceStepId != each.SourceStepId || binding.OutputPath != each.OutputPath))
                    errors.Add($"Step '{id}' must select the same array as forEach to bind its current item.");
                if (binding.Transform is { } transform && !ValidTransform(transform, previous))
                    errors.Add($"Step '{id}' has an invalid transformation for '{binding.Argument}'.");
            }
            foreach (var dependency in step.DependsOnOutputsFrom)
                if (!previous.Contains(dependency) && !previousOutputs.Contains(dependency))
                    errors.Add($"Step '{id}' depends on unknown or later output '{dependency}'.");
            if (string.IsNullOrWhiteSpace(id) || !previous.Add(id))
                errors.Add($"Step ID '{id}' is empty or duplicated.");
            foreach (var output in step.ProducesOutputs)
                if (string.IsNullOrWhiteSpace(output.Name) || stepIds.Contains(output.Name) || !previousOutputs.Add(output.Name))
                    errors.Add($"Output name '{output.Name}' is invalid or duplicated. Use step-ID bindings for repeated capabilities.");
        }
    }

    private static bool ValidOutputPath(string? path) =>
        path is not null && (path.Length == 0 || path.Split('.').All(part => !string.IsNullOrWhiteSpace(part)));

    private static bool ValidTransform(StepBindingTransform transform, HashSet<string> previous)
    {
        if (transform.Kind == StepBindingTransformKind.ReadableText)
            return transform.Directory is null && transform.DirectoryFrom is null && transform.Prefix is null &&
                transform.Suffix is null && transform.Extension is null;
        if (transform.Kind != StepBindingTransformKind.ComposeFilePath)
            return false;

        var validDirectory = transform.Directory is { Length: > 0 } directory
            ? transform.DirectoryFrom is null && Path.IsPathFullyQualified(directory)
            : transform.Directory is null && transform.DirectoryFrom is { SourceStepId: { } source } selector &&
                previous.Contains(source) && ValidOutputPath(selector.OutputPath);
        return validDirectory && TaskOutputBindings.ValidFileNameFragment(transform.Prefix) &&
            TaskOutputBindings.ValidFileNameFragment(transform.Suffix) &&
            TaskOutputBindings.ValidFileNameFragment(transform.Extension) &&
            (string.IsNullOrEmpty(transform.Extension) ||
                transform.Extension.Length > 1 && transform.Extension[0] == '.');
    }

    private void ValidateBudgets(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        TimeSpan totalEstimatedTime = TimeSpan.Zero;
        foreach (var step in plan.Steps)
        {
            totalEstimatedTime = totalEstimatedTime.Add(step.Timeout);
        }
        if (totalEstimatedTime > plan.TimeBudget)
        {
            warnings.Add($"Total estimated step time ({totalEstimatedTime}) exceeds plan TimeBudget ({plan.TimeBudget})");
        }

        if (plan.Steps.Count > plan.MaxStepBudget)
        {
            errors.Add($"Step count ({plan.Steps.Count}) exceeds MaxStepBudget ({plan.MaxStepBudget})");
        }
    }

    private void ValidateRiskTiers(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        var maxStepRisk = plan.Steps.Max(s => (int)s.DeclaredRiskTier);
        if (maxStepRisk > (int)plan.MaxRiskTier)
        {
            errors.Add($"Step risk tier exceeds plan MaxRiskTier: step has {(RiskTier)maxStepRisk}, plan allows {plan.MaxRiskTier}");
        }

        // Count high-risk steps
        var highRiskCount = plan.Steps.Count(s => s.DeclaredRiskTier >= RiskTier.High);
        if (highRiskCount > 3)
        {
            warnings.Add($"Plan has {highRiskCount} high-risk steps");
        }
    }

    private void ValidateCapabilities(ExecutionPlan plan, List<string> errors, List<string> warnings)
    {
        var outputs = new Dictionary<string, Type?>(StringComparer.Ordinal);
        foreach (var step in plan.Steps)
        {
            var metadata = _capabilityRegistry.TryGetMetadata(step.CapabilityId, out var meta) ? meta : null;
            if (metadata == null)
            {
                errors.Add($"Step {step.StepIndex}: Capability '{step.CapabilityId.Value}' not found in registry");
                continue;
            }

            // Validate arguments against capability schema (simplified)
            // In production, would use JSON schema validation
            try
            {
                var json = JsonSerializer.SerializeToElement(step.Arguments);
                if (plan.IsAiGenerated && _schemas?.GetArgumentType(step.CapabilityId) is { } argumentType)
                    ValidateArguments(step, argumentType, json, outputs, errors);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
            {
                errors.Add($"Step {step.StepIndex}: Arguments not serializable: {ex.Message}");
            }

            if (plan.IsAiGenerated && metadata.Visibility == CapabilityVisibility.SystemOnly)
                errors.Add($"Step {step.StepIndex}: Capability '{step.CapabilityId.Value}' is internal.");
            outputs[TaskOutputBindings.Id(step)] = step.ForEach is not null
                ? metadata.OutputType?.MakeArrayType() : metadata.OutputType;

            // Check risk tier consistency - ERROR if declared risk is lower than capability's registered risk
            // This prevents AI from downgrading risk to bypass confirmation requirements
            if (step.DeclaredRiskTier < metadata.RiskTier)
            {
                errors.Add($"Step {step.StepIndex}: Declared risk tier ({step.DeclaredRiskTier}) lower than capability's registered risk ({metadata.RiskTier}). This would bypass security checks.");
            }
        }
    }

    private static void ValidateArguments(ExecutionStep step, Type argumentType, JsonElement json,
        IReadOnlyDictionary<string, Type?> outputs, List<string> errors)
    {
        var bindings = (step.ForEach is { } each ? step.InputBindings.Append(each) : step.InputBindings).ToArray();
        var bound = bindings.Where(binding => !string.IsNullOrWhiteSpace(binding?.Argument))
            .Select(binding => binding.Argument).ToHashSet(StringComparer.OrdinalIgnoreCase);
        errors.AddRange(CapabilityArgumentCheck.Check(argumentType, json, bound)
            .Select(problem => $"Step {step.StepIndex}: {problem.Message}"));
        if (json.ValueKind != JsonValueKind.Object) return;

        var fields = CapabilityArgumentCheck.Fields(argumentType);
        var assigned = json.EnumerateObject().Select(argument => argument.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in bindings)
        {
            if (binding is null || string.IsNullOrWhiteSpace(binding.Argument))
                continue;
            if (!assigned.Add(binding.Argument) || !fields.TryGetValue(binding.Argument, out var field))
            {
                errors.Add($"Step {step.StepIndex}: Unknown or duplicate destination argument '{binding.Argument}'.");
                continue;
            }

            var sourceType = SelectType(outputs, binding.SourceStepId, binding.OutputPath);
            if (binding.UseCurrentItem || ReferenceEquals(binding, step.ForEach))
                sourceType = CollectionElementType(sourceType);
            var targetType = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
            var compatible = binding.Transform?.Kind switch
            {
                StepBindingTransformKind.ReadableText => targetType == typeof(string) &&
                    (sourceType is not null || binding.OutputPath == "" && !binding.UseCurrentItem),
                StepBindingTransformKind.ComposeFilePath => targetType == typeof(string) && sourceType == typeof(string) &&
                    (binding.Transform.DirectoryFrom is not { } dir ||
                        SelectType(outputs, dir.SourceStepId, dir.OutputPath) == typeof(string)),
                _ => sourceType is not null && targetType.IsAssignableFrom(sourceType)
            };
            if (!compatible)
                errors.Add($"Step {step.StepIndex}: Output binding for '{binding.Argument}' has an incompatible or unknown type.");
        }
    }

    private static Type? SelectType(IReadOnlyDictionary<string, Type?> outputs, string? source, string? path)
    {
        if (source is null || path is null || !outputs.TryGetValue(source, out var type))
            return null;
        foreach (var name in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
            type = type?.GetProperties().FirstOrDefault(property => CapabilityArgumentCheck.JsonName(property) == name)?.PropertyType;
        return type is null ? null : Nullable.GetUnderlyingType(type) ?? type;
    }

    private static Type? CollectionElementType(Type? type) => type == typeof(string) ? null :
        type?.GetInterfaces().Prepend(type).FirstOrDefault(t => t.IsGenericType &&
            t.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
}
