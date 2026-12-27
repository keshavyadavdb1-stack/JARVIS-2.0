using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-VOICE-001 — SetVoicePersona. Preference only; does not capture audio.</summary>
public sealed class SetVoicePersonaHandler : CapabilityHandlerBase<SetVoicePersonaArgs>
{
    private readonly IMemoryWrite _write;
    private readonly Func<string, string?>? _resolve;
    private readonly Action<string>? _apply;

    public SetVoicePersonaHandler(IMemoryWrite write, ILogger<SetVoicePersonaHandler> logger,
        Func<string, string?>? resolve = null, Action<string>? apply = null) : base(logger)
    {
        _write = write;
        _resolve = resolve;
        _apply = apply;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(SetVoicePersonaArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.PersonaId))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "SetVoicePersona requires 'personaId'.");

        var persona = _resolve is null ? args.PersonaId : _resolve(args.PersonaId.Trim());
        if (persona is null)
            return CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                "That persona is unavailable with the active speech provider.");

        var write = await _write.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = $"voice.persona={persona}",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "user:voice-persona",
            CorrelationId = JARVIS.Contracts.Common.CorrelationId.New()
        }, ct);
        if (!write.Committed)
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, "I couldn't save the voice persona preference.", sw.Elapsed);
        _apply?.Invoke(persona);
        sw.Stop();
        return CapabilityResult.Success(new { personaId = persona, applied = _apply is not null }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SetVoicePersona,
        Version = SemanticVersion.V1,
        DisplayName = "Set Voice Persona",
        Description = "Stores the preferred TTS persona. Does not open the microphone (THR-VOI-01).",
        CategoryCode = "VOICE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "VOICE.Persona",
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

public sealed record SetVoicePersonaArgs
{
    public required string PersonaId { get; init; }
}
