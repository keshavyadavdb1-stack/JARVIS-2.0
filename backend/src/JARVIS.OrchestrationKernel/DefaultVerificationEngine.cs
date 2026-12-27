using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Default verification engine.
/// Verifies step results against expected outcomes.
/// </summary>
internal sealed class DefaultVerificationEngine : IVerificationEngine
{
    private readonly ILogger<DefaultVerificationEngine> _logger;

    public DefaultVerificationEngine(ILogger<DefaultVerificationEngine> logger)
    {
        _logger = logger;
    }

    public Task<VerificationResult> VerifyAsync(
        ExecutionStep step,
        StepExecutionResult result,
        IReadOnlyDictionary<string, object> context,
        CancellationToken ct = default)
    {
        _logger.LogDebug("[VerificationEngine] Verifying step {StepIndex}: {Capability}", 
            step.StepIndex, step.CapabilityId.Value);

        ct.ThrowIfCancellationRequested();
        if (result.Status != StepExecutionStatus.Completed ||
            result.CapabilityResult?.Outcome != CapabilityResultOutcome.Success)
            return Task.FromResult(new VerificationResult
            {
                Status = StepVerificationStatus.Unverified,
                FailureReason = result.ErrorMessage ?? "The capability did not complete."
            });

        // Only a capability with a real postcondition can be verified. Reporting every other
        // action as verified made "Verified" meaningless and let unconfirmed work pass as done.
        var id = step.CapabilityId;
        if (!HasPostcondition(id))
            return Task.FromResult(new VerificationResult { Status = StepVerificationStatus.HandlerReported });

        var payload = JsonSerializer.SerializeToElement(result.CapabilityResult.OutputPayload);
        var path = ReadAbsolutePath(payload, id == CapabilityId.MoveFile ? "destination" : "path");
        var confirmed = path is not null && (id == CapabilityId.CreateFolder
            ? Directory.Exists(path)
            : File.Exists(path));
        if (confirmed && id == CapabilityId.MoveFile)
        {
            var source = ReadAbsolutePath(payload, "source");
            confirmed = source is not null && !File.Exists(source);
        }

        return Task.FromResult(new VerificationResult
        {
            Status = confirmed ? StepVerificationStatus.IndependentlyVerified : StepVerificationStatus.Unverified,
            FailureReason = confirmed ? null : "I couldn't verify the requested file or folder change."
        });
    }

    private static bool HasPostcondition(CapabilityId id) =>
        id == CapabilityId.CreateFolder || id == CapabilityId.CreateFile || id == CapabilityId.MoveFile;

    private static string? ReadAbsolutePath(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String && property.GetString() is { } value && Path.IsPathFullyQualified(value)
            ? value : null;
}
