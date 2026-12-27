using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-VOICE-002 — SetWakeWordSensitivity. Preference only; no idle audio persistence.</summary>
public sealed class SetWakeWordSensitivityHandler : CapabilityHandlerBase<SetWakeWordSensitivityArgs>
{
    private readonly IMemoryWrite _write;
    private readonly Action<double>? _apply;

    public SetWakeWordSensitivityHandler(IMemoryWrite write, ILogger<SetWakeWordSensitivityHandler> logger,
        Action<double>? apply = null) : base(logger)
    {
        _write = write;
        _apply = apply;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(SetWakeWordSensitivityArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var value = args.Sensitivity ?? 0.5;
        if (!double.IsFinite(value))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "Sensitivity must be a number.");
        var level = Math.Clamp(value, 0.1, 1.0);
        var write = await _write.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = $"voice.wakeSensitivity={level:0.00}",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "user:wake-sensitivity",
            CorrelationId = JARVIS.Contracts.Common.CorrelationId.New()
        }, ct);
        if (!write.Committed)
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                "I couldn't save the wake-word sensitivity preference.", sw.Elapsed);
        _apply?.Invoke(level);
        sw.Stop();
        return CapabilityResult.Success(new { sensitivity = level, applied = _apply is not null }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SetWakeWordSensitivity,
        Version = SemanticVersion.V1,
        DisplayName = "Set Wake Word Sensitivity",
        Description = "Stores wake-word sensitivity. Does not persist idle audio (THR-VOI-01).",
        CategoryCode = "VOICE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "VOICE.Wake",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(3),
        MaxTimeout = TimeSpan.FromSeconds(8),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetWakeWordSensitivityArgs
{
    public double? Sensitivity { get; init; }
}
