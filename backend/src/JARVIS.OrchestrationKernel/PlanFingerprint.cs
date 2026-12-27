using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Computes and verifies cryptographic fingerprints of execution plans.
/// Binds user approval to the exact plan content to prevent post-approval modifications.
/// </summary>
public static class PlanFingerprint
{
    internal static ExecutionPlan Snapshot(ExecutionPlan plan) => plan with
    {
        Steps = Array.AsReadOnly(plan.Steps.Select(step => step with
        {
            Arguments = SnapshotArguments(step.Arguments),
            DependsOnOutputsFrom = Array.AsReadOnly(step.DependsOnOutputsFrom.ToArray()),
            ProducesOutputs = Array.AsReadOnly(step.ProducesOutputs.ToArray()),
            InputBindings = Array.AsReadOnly(step.InputBindings.ToArray())
        }).ToArray())
    };

    private static object SnapshotArguments(object arguments)
    {
        if (arguments is not IDictionary<string, object> dictionary)
            return JsonSerializer.SerializeToElement(arguments);

        return new ReadOnlyDictionary<string, object>(
            dictionary.ToDictionary(entry => entry.Key, entry => SnapshotValue(entry.Value), StringComparer.Ordinal));
    }

    private static object SnapshotValue(object value)
    {
        // Preserve the scalar types handed to existing policy and dispatcher consumers.
        if (value is null or string or decimal or DateTime or DateTimeOffset or TimeSpan or Guid ||
            value.GetType().IsPrimitive || value.GetType().IsEnum)
            return value!;
        return JsonSerializer.SerializeToElement(value);
    }

    /// <summary>
    /// Computes a canonical SHA-256 fingerprint of the validated execution plan.
    /// Includes: plan ID, steps (capability IDs, arguments, dependencies), max risk tier, and registered capability risk tiers.
    /// </summary>
    public static string Compute(ExecutionPlan plan, ICapabilityRegistry capabilityRegistry)
    {
        var allCapabilities = capabilityRegistry.Discover();
        var capabilityDict = allCapabilities.ToDictionary(c => c.CapabilityId, c => c);
        var canonical = BuildCanonicalRepresentation(plan, capabilityDict);
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Verifies that the plan's current fingerprint matches the approved fingerprint.
    /// Returns true if they match, false if the plan has been modified after approval.
    /// </summary>
    public static bool Verify(ExecutionPlan plan, ICapabilityRegistry capabilityRegistry, string? approvedFingerprint)
    {
        if (string.IsNullOrEmpty(approvedFingerprint))
            return false; // No approved fingerprint to verify against

        var currentFingerprint = Compute(plan, capabilityRegistry);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(currentFingerprint),
            Encoding.UTF8.GetBytes(approvedFingerprint));
    }

    private static string BuildCanonicalRepresentation(ExecutionPlan plan, IReadOnlyDictionary<CapabilityId, CapabilityMetadata> capabilityRegistry)
    {
        using var ms = new MemoryStream();
        using var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = false });

        writer.WriteStartObject();

        writer.WriteString("planId", plan.PlanId);
        writer.WriteNumber("maxRiskTier", (int)plan.MaxRiskTier);
        writer.WriteBoolean("requiresConfirmation", plan.RequiresConfirmation);
        writer.WriteNumber("timeBudgetTicks", plan.TimeBudget.Ticks);
        writer.WriteNumber("stepCount", plan.Steps.Count);

        writer.WriteStartArray("steps");
        foreach (var step in plan.Steps)
        {
            writer.WriteStartObject();
            writer.WriteNumber("stepIndex", step.StepIndex);
            writer.WriteString("stepId", step.StepId);
            writer.WriteNumber("failurePolicy", (int)step.FailurePolicy);
            writer.WriteNumber("idempotencyClass", (int)step.IdempotencyClass);
            writer.WriteNumber("timeoutTicks", step.Timeout.Ticks);
            writer.WriteString("idempotencyKey", step.IdempotencyKey);
            writer.WriteString("capabilityId", step.CapabilityId.Value);

            // Include registered capability risk tier (authoritative)
            if (capabilityRegistry.TryGetValue(step.CapabilityId, out var meta))
            {
                writer.WriteNumber("registeredRiskTier", (int)meta.RiskTier);
            }
            else
            {
                writer.WriteNumber("registeredRiskTier", 99); // Unknown/missing
            }

            // Include step's declared risk tier
            writer.WriteNumber("declaredRiskTier", (int)step.DeclaredRiskTier);

            // Include arguments (serialized canonically)
            writer.WriteString("arguments", SerializeArgumentsCanonically(step.Arguments));

            // Include dependencies
            writer.WriteStartArray("dependencies");
            foreach (var dep in step.DependsOnOutputsFrom.OrderBy(d => d))
            {
                writer.WriteStringValue(dep);
            }
            writer.WriteEndArray();
            writer.WritePropertyName("inputBindings");
            JsonSerializer.Serialize(writer, step.InputBindings);
            writer.WritePropertyName("forEach");
            JsonSerializer.Serialize(writer, step.ForEach);
            writer.WritePropertyName("producesOutputs");
            JsonSerializer.Serialize(writer, step.ProducesOutputs);

            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteEndObject();
        writer.Flush();

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // Preserve the exact argument names and values that the dispatcher serializes.
    internal static string SerializeArgumentsCanonically(object? arguments) => JsonSerializer.Serialize(arguments);
}
