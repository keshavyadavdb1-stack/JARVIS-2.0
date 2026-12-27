using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-CFG-001 — GetConfigValue. Never returns secret-classified keys (IFC-IP-02).</summary>
public sealed class GetConfigValueHandler : CapabilityHandlerBase<GetConfigValueArgs>
{
    private readonly IConfigurationSnapshot _config;

    public GetConfigValueHandler(IConfigurationSnapshot config, ILogger<GetConfigValueHandler> logger)
        : base(logger) => _config = config;

    protected override Task<CapabilityResult> ExecuteAsync(GetConfigValueArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Key))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "GetConfigValue requires 'key'."));

        try
        {
            var found = _config.TryGet<string>(args.Key, out var value);
            sw.Stop();
            return Task.FromResult(CapabilityResult.Success(new
            {
                key = args.Key,
                found,
                value,
                restartRequired = _config.IsRestartRequired(args.Key)
            }, sw.Elapsed));
        }
        catch (InvalidOperationException ex)
        {
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.GetConfigValue,
        Version = SemanticVersion.V1,
        DisplayName = "Get Config Value",
        Description = "Reads a non-secret configuration key from the layered snapshot.",
        CategoryCode = "CFG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "CFG.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(2),
        MaxTimeout = TimeSpan.FromSeconds(5),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetConfigValueArgs
{
    public required string Key { get; init; }
}
