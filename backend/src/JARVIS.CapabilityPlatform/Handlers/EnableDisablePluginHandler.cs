using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-PLUG-002 — EnableDisablePlugin via IFC-PP-01. Quarantine never self-clears.</summary>
public sealed class EnableDisablePluginHandler : CapabilityHandlerBase<EnableDisablePluginArgs>
{
    private readonly IPluginLifecycle _plugins;

    public EnableDisablePluginHandler(IPluginLifecycle plugins, ILogger<EnableDisablePluginHandler> logger)
        : base(logger) => _plugins = plugins;

    protected override async Task<CapabilityResult> ExecuteAsync(EnableDisablePluginArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.PluginId))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "EnableDisablePlugin requires 'pluginId'.");

        var result = args.Enable == true
            ? await _plugins.EnableAsync(args.PluginId, ct)
            : await _plugins.DisableAsync(args.PluginId, ct);
        sw.Stop();
        return result.Succeeded
            ? CapabilityResult.Success(new { args.PluginId, enabled = args.Enable == true }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                result.FailureDetail ?? "plugin lifecycle failed", sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.EnableDisablePlugin,
        Version = SemanticVersion.V1,
        DisplayName = "Enable or Disable Plugin",
        Description = "Enables or disables an installed first-party plugin. Quarantined plugins stay quarantined.",
        CategoryCode = "PLUG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "PLUG.Lifecycle",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record EnableDisablePluginArgs
{
    public required string PluginId { get; init; }
    public bool? Enable { get; init; }
}
