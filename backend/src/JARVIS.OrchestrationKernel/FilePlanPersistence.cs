using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Bounded, default-deny persistence of plan diagnostics.
/// Only allowlisted operational metadata is written: plan/step identity, capability identity,
/// state, status, verification status, typed failure classification, timings and counts.
/// Plan text, arguments, capability payloads and free-text errors are never serialized.
/// </summary>
internal sealed class FilePlanPersistence : IPlanPersistence
{
    private const int SchemaVersion = 1;
    private const int DefaultRetentionDays = 7;
    private const int DefaultMaxFiles = 200;
    private const string PlanArtifactSuffix = ".plan.meta.json";
    private const string StepArtifactSuffix = ".steps.meta.jsonl";

    private readonly string _storagePath;
    private readonly ILogger<FilePlanPersistence> _logger;
    private readonly TimeSpan _retention;
    private readonly int _maxFiles;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public FilePlanPersistence(ILogger<FilePlanPersistence> logger, IConfiguration? configuration = null)
    {
        _logger = logger;
        _storagePath = configuration?["JARVIS:PlanDirectory"] ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "JARVIS", "Plans");
        var retentionDays = int.TryParse(configuration?["JARVIS:PlanRetentionDays"],
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days > 0
            ? days : DefaultRetentionDays;
        _retention = TimeSpan.FromDays(retentionDays);
        _maxFiles = int.TryParse(configuration?["JARVIS:PlanMaxFiles"],
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) && max > 0
            ? max : DefaultMaxFiles;
        Directory.CreateDirectory(_storagePath);
    }

    public async Task SaveAsync(ExecutionPlan plan, PlanExecutionState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var record = PlanMetadataRecord.From(plan, state, DateTimeOffset.UtcNow);
        var filePath = Path.Combine(_storagePath, ArtifactFileName(plan.PlanId, PlanArtifactSuffix));
        var json = JsonSerializer.Serialize(record, _jsonOptions);
        await _writeGate.WaitAsync(ct);
        try
        {
            await WriteAtomicallyAsync(filePath, json, ct);
            _logger.LogDebug("[PlanPersistence] Saved plan metadata {PlanId} state {State}", plan.PlanId, state);
            PruneDiagnosticArtifacts();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SaveStepResultAsync(string planId, StepExecutionResult result, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentNullException.ThrowIfNull(result);
        var record = StepResultMetadata.From(planId, result, DateTimeOffset.UtcNow);
        var filePath = Path.Combine(_storagePath, ArtifactFileName(planId, StepArtifactSuffix));
        var line = JsonSerializer.Serialize(record, _jsonOptions) + "\n";
        await _writeGate.WaitAsync(ct);
        try
        {
            await AppendLineAsync(filePath, line, ct);
            _logger.LogDebug("[PlanPersistence] Saved step metadata {PlanId} step {StepIndex}", planId, result.StepIndex);
            PruneDiagnosticArtifacts();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task<ExecutionPlan?> LoadAsync(string planId, CancellationToken ct = default)
    {
        // Plans are recorded for diagnostics only; request text, goal and arguments
        // are deliberately not persisted, so no executable plan can be reconstructed.
        return Task.FromResult<ExecutionPlan?>(null);
    }

    public async Task<IReadOnlyList<StepExecutionResult>> LoadStepResultsAsync(string planId, CancellationToken ct = default)
    {
        var filePath = Path.Combine(_storagePath, ArtifactFileName(planId, StepArtifactSuffix));
        if (!File.Exists(filePath))
            return Array.Empty<StepExecutionResult>();

        var json = await File.ReadAllTextAsync(filePath, ct);
        var results = new List<StepExecutionResult>();
        foreach (var line in json.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var record = JsonSerializer.Deserialize<StepResultMetadata>(line, _jsonOptions);
                if (record is { SchemaVersion: SchemaVersion })
                    results.Add(record.ToStepExecutionResult());
                else
                    _logger.LogDebug("[PlanPersistence] Skipping unrecognized step metadata record for {PlanId}", planId);
            }
            catch (JsonException)
            {
                _logger.LogDebug("[PlanPersistence] Skipping unreadable step metadata record for {PlanId}", planId);
            }
        }
        return results;
    }

    private static string ArtifactFileName(string planId, string suffix)
    {
        if (string.IsNullOrWhiteSpace(planId) ||
            planId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            planId is "." or "..")
            throw new ArgumentException("Invalid plan identifier.", nameof(planId));
        return planId + suffix;
    }

    private async Task WriteAtomicallyAsync(string filePath, string content, CancellationToken ct)
    {
        var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, content, Encoding.UTF8, ct);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("[PlanPersistence] Could not remove temporary file: {Error}", cleanupError.GetType().Name);
            }
            throw;
        }
    }

    private static async Task AppendLineAsync(string filePath, string line, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(line);
        await using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite, 4096, useAsync: true);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// Removes only this persistence's own diagnostic artifacts (new-suffix files) that exceed
    /// the retention window or file cap. Legacy plan files and unrelated files are never touched.
    /// </summary>
    private void PruneDiagnosticArtifacts()
    {
        try
        {
            var cutoff = DateTime.UtcNow - _retention;
            var retained = new List<FileInfo>();
            foreach (var path in Directory.EnumerateFiles(_storagePath))
            {
                if (!IsDiagnosticArtifact(Path.GetFileName(path))) continue;
                var info = new FileInfo(path);
                if (info.LastWriteTimeUtc < cutoff)
                {
                    TryDelete(info);
                    continue;
                }
                retained.Add(info);
            }

            if (retained.Count <= _maxFiles) return;
            foreach (var info in retained.OrderBy(i => i.LastWriteTimeUtc).Take(retained.Count - _maxFiles))
                TryDelete(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            _logger.LogDebug("[PlanPersistence] Retention cleanup skipped: {Error}", ex.GetType().Name);
        }
    }

    private static bool IsDiagnosticArtifact(string fileName) =>
        fileName.EndsWith(PlanArtifactSuffix, StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(StepArtifactSuffix, StringComparison.OrdinalIgnoreCase) ||
        (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
         (fileName.Contains(PlanArtifactSuffix + ".", StringComparison.OrdinalIgnoreCase) ||
          fileName.Contains(StepArtifactSuffix + ".", StringComparison.OrdinalIgnoreCase)));

    private void TryDelete(FileInfo info)
    {
        try { info.Delete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("[PlanPersistence] Could not remove expired artifact: {Error}", ex.GetType().Name);
        }
    }

    private sealed record PlanMetadataRecord
    {
        public int SchemaVersion { get; init; } = FilePlanPersistence.SchemaVersion;
        public string PlanId { get; init; } = string.Empty;
        public PlanExecutionState State { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public int Version { get; init; }
        public RiskTier MaxRiskTier { get; init; }
        public bool RequiresConfirmation { get; init; }
        public bool IsAiGenerated { get; init; }
        public int MaxStepBudget { get; init; }
        public long TimeBudgetTicks { get; init; }
        public IReadOnlyList<PlanStepMetadata> Steps { get; init; } = [];

        public static PlanMetadataRecord From(ExecutionPlan plan, PlanExecutionState state, DateTimeOffset updatedAt) => new()
        {
            PlanId = plan.PlanId,
            State = state,
            UpdatedAt = updatedAt,
            CreatedAt = plan.CreatedAt,
            Version = plan.Version,
            MaxRiskTier = plan.MaxRiskTier,
            RequiresConfirmation = plan.RequiresConfirmation,
            IsAiGenerated = plan.IsAiGenerated,
            MaxStepBudget = plan.MaxStepBudget,
            TimeBudgetTicks = plan.TimeBudget.Ticks,
            Steps = plan.Steps.Select(PlanStepMetadata.From).ToList()
        };
    }

    private sealed record PlanStepMetadata
    {
        public int StepIndex { get; init; }
        public string? StepId { get; init; }
        public string CapabilityId { get; init; } = string.Empty;
        public RiskTier DeclaredRiskTier { get; init; }
        public IdempotencyClass IdempotencyClass { get; init; }
        public StepFailurePolicy FailurePolicy { get; init; }
        public long TimeoutTicks { get; init; }
        public IReadOnlyList<string> DependsOnOutputsFrom { get; init; } = [];
        public IReadOnlyList<string> ProducesOutputs { get; init; } = [];

        public static PlanStepMetadata From(ExecutionStep step) => new()
        {
            StepIndex = step.StepIndex,
            StepId = step.StepId,
            CapabilityId = step.CapabilityId.Value,
            DeclaredRiskTier = step.DeclaredRiskTier,
            IdempotencyClass = step.IdempotencyClass,
            FailurePolicy = step.FailurePolicy,
            TimeoutTicks = step.Timeout.Ticks,
            DependsOnOutputsFrom = step.DependsOnOutputsFrom.ToList(),
            ProducesOutputs = step.ProducesOutputs.Select(output => output.Name).ToList()
        };
    }

    private sealed record StepResultMetadata
    {
        public int SchemaVersion { get; init; } = FilePlanPersistence.SchemaVersion;
        public string PlanId { get; init; } = string.Empty;
        public int StepIndex { get; init; }
        public string? StepId { get; init; }
        public string CapabilityId { get; init; } = string.Empty;
        public StepExecutionStatus Status { get; init; }
        public StepVerificationStatus VerificationStatus { get; init; }
        public CapabilityResultOutcome? CapabilityOutcome { get; init; }
        public CapabilityFailureCause? FailureCause { get; init; }
        public string? ErrorClassification { get; init; }
        public long DurationTicks { get; init; }
        public long CapabilityDurationTicks { get; init; }
        public DateTimeOffset StartedAt { get; init; }
        public DateTimeOffset CompletedAt { get; init; }
        public int IterationCount { get; init; }
        public DateTimeOffset RecordedAt { get; init; }

        public static StepResultMetadata From(string planId, StepExecutionResult result, DateTimeOffset recordedAt) => new()
        {
            PlanId = planId,
            StepIndex = result.StepIndex,
            StepId = result.StepId,
            CapabilityId = result.CapabilityId.Value,
            Status = result.Status,
            VerificationStatus = result.VerificationStatus,
            CapabilityOutcome = result.CapabilityResult?.Outcome,
            FailureCause = result.CapabilityResult?.FailureCause,
            ErrorClassification = Classify(result),
            DurationTicks = result.Duration.Ticks,
            CapabilityDurationTicks = result.CapabilityResult?.ExecutionDuration.Ticks ?? 0,
            StartedAt = result.StartedAt,
            CompletedAt = result.CompletedAt,
            IterationCount = result.Iterations?.Count ?? 0,
            RecordedAt = recordedAt
        };

        private static string? Classify(StepExecutionResult result)
        {
            if (result.CapabilityResult is { Outcome: CapabilityResultOutcome.PartialSuccess }) return "PartialSuccess";
            if (result.CapabilityResult is { Outcome: CapabilityResultOutcome.Indeterminate }) return "Indeterminate";
            if (result.CapabilityResult is { Outcome: CapabilityResultOutcome.Failure } failure)
                return $"CapabilityFailure:{failure.FailureCause ?? CapabilityFailureCause.Unknown}";
            if (result.VerificationStatus == StepVerificationStatus.Unverified) return "VerificationUnverified";
            if (result.Status == StepExecutionStatus.Skipped) return "Skipped";
            if (result.Status == StepExecutionStatus.Failed) return "StepFailed";
            return null;
        }

        public StepExecutionResult ToStepExecutionResult() => new()
        {
            StepIndex = StepIndex,
            StepId = StepId,
            CapabilityId = new CapabilityId(CapabilityId),
            Status = Status,
            VerificationStatus = VerificationStatus,
            ErrorMessage = ErrorClassification,
            Duration = TimeSpan.FromTicks(DurationTicks),
            StartedAt = StartedAt,
            CompletedAt = CompletedAt
        };
    }
}