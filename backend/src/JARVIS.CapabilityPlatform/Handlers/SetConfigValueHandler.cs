using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-CFG-002 — SetConfigValue. Never writes secrets (IFC-IP-01/02).</summary>
public sealed class SetConfigValueHandler : CapabilityHandlerBase<SetConfigValueArgs>
{
    private readonly IConfigurationMutation _mutation;

    public SetConfigValueHandler(IConfigurationMutation mutation, ILogger<SetConfigValueHandler> logger)
        : base(logger) => _mutation = mutation;

    protected override async Task<CapabilityResult> ExecuteAsync(SetConfigValueArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Key) || args.Value is null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "SetConfigValue requires 'key' and 'value'.");

        var result = await _mutation.SetAsync(args.Key, args.Value, ct);
        sw.Stop();
        if (!result.Succeeded)
            return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                result.FailureDetail ?? "rejected", sw.Elapsed);
        return CapabilityResult.Success(new
        {
            key = args.Key,
            restartRequired = result.RestartRequired
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SetConfigValue,
        Version = SemanticVersion.V1,
        DisplayName = "Set Config Value",
        Description = "Writes an allowlisted user setting and reports when it takes effect.",
        CategoryCode = "CFG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "CFG.Write",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record SetConfigValueArgs
{
    public required string Key { get; init; }
    [System.ComponentModel.DataAnnotations.Required(AllowEmptyStrings = true)]
    public required string Value { get; init; }
}
